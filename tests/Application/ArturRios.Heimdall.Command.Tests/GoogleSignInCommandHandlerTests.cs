using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for GoogleSignInCommandHandler (UC-25): both halves of the main flow — sign-up on a
// first visit (FR-GO-09) and sign-in on every later one (FR-GO-10) — the claims of the issued token
// (FR-GO-04), AF-25a (token fails verification), AF-25b (scope missing, deleted, or with the setting
// off), AF-25c (address taken in the scope by a Google User or a User person), AF-25d (the Google
// User is logically deleted), AF-25f (a sign-up whose address Google does not vouch for) and AF-25g
// (a nonce the token does not carry). The per-scope reach of the uniqueness rules (FR-GO-06/07/08) is pinned
// by the two "another scope" tests. The 401/403-by-attribute flows do not apply — the endpoint is
// anonymous — and the end-to-end behavior is covered by AuthControllerGoogleSignInTests. The scope's
// registration mode (FR-RI-23, AF-25h, AF-25i) is the last region: a code required, optional or refused
// for a sign-up, and ignored for a Google User that already exists.
public class GoogleSignInCommandHandlerTests
{
    private const string GoogleSubject = "google-sub-1234567890";
    private const string Email = "signer@gmail.test";

    private static readonly DateTime s_tokenExpiry = new(2026, 8, 3, 12, 0, 0, DateTimeKind.Utc);

    private static GoogleIdTokenPayload Payload(
        string subject = GoogleSubject,
        string email = Email,
        bool? emailVerified = true,
        string? name = "Google Signer",
        string? pictureUrl = "https://lh3.googleusercontent.test/a/photo",
        string? tokenId = "jti-1") =>
        new(subject, email, emailVerified, name, pictureUrl, TokenId: tokenId, ExpiresAt: s_tokenExpiry);

    /// <summary>A verifier that accepts every token and returns <paramref name="payload" />.</summary>
    private static IGoogleIdTokenVerifier Verifier(GoogleIdTokenPayload? payload)
    {
        var verifier = new Mock<IGoogleIdTokenVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<string>())).ReturnsAsync(payload);
        return verifier.Object;
    }

    /// <summary>An issuer that records the subject it was handed, so the claims can be asserted.</summary>
    private static (IAuthTokenIssuer issuer, Mock<IAuthTokenIssuer> mock) TokenIssuer()
    {
        var issuer = new Mock<IAuthTokenIssuer>();
        issuer
            .Setup(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()))
            .ReturnsAsync(new AuthToken("issued-token", s_tokenExpiry));
        return (issuer.Object, issuer);
    }

    /// <summary>
    ///     A redemption over an empty invitation store, for the tests that present no code: it is never asked
    ///     anything, and would find nothing if it were.
    /// </summary>
    private static readonly IInvitationRedemption s_noInvitations = new InvitationRedemption(
        new InMemoryRegistrationInvitations(new AsyncFakeRepository<RegistrationInvitation, long>()),
        InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

    /// <summary>
    ///     A scope with Google sign-in on, in an open mode unless the test names one: the tests written before
    ///     FR-RI-23 sign up without a code, which only an open mode allows.
    /// </summary>
    private static async Task<Scope> SeedScopeAsync(
        AsyncFakeRepository<Scope, long> scopes, bool googleSignInEnabled = true, bool isDeleted = false,
        RegistrationModes mode = RegistrationModes.OpenWithoutInvites)
    {
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = $"scope-{Guid.NewGuid():N}",
            GoogleSignInEnabled = googleSignInEnabled,
            RegistrationMode = mode,
            IsDeleted = isDeleted
        };

        await scopes.CreateAsync(scope);

        return scope;
    }

    private static async Task<GoogleUser> SeedGoogleUserAsync(
        AsyncFakeRepository<GoogleUser, long> googleUsers,
        Scope scope,
        string googleId = GoogleSubject,
        string email = Email,
        bool isDeleted = false,
        bool emailVerified = true)
    {
        // Bogus fills the descriptive fields; only what the lookups read is pinned.
        var googleUser = new Bogus.Faker<GoogleUser>()
            .RuleFor(x => x.PublicId, _ => Guid.NewGuid())
            .RuleFor(x => x.GoogleId, _ => googleId)
            .RuleFor(x => x.Email, _ => email)
            .RuleFor(x => x.ScopeId, _ => scope.Id)
            .RuleFor(x => x.IsDeleted, _ => isDeleted)
            .RuleFor(x => x.EmailVerified, _ => emailVerified)
            .Generate();

        await googleUsers.CreateAsync(googleUser);

        return googleUser;
    }

    private static async Task SeedUserPersonAsync(
        AsyncFakeRepository<Person, long> persons, Scope scope, string email, bool isDeleted = false)
    {
        var person = new Bogus.Faker<Person>()
            .RuleFor(p => p.PublicId, _ => Guid.NewGuid())
            .RuleFor(p => p.Email, _ => email)
            .RuleFor(p => p.RoleId, _ => (long)Roles.User)
            .RuleFor(p => p.IsDeleted, _ => isDeleted)
            .RuleFor(p => p.ScopeMembership, _ => new ScopeUser { ScopeId = scope.Id })
            .Generate();

        await persons.CreateAsync(person);
    }

    private static GoogleSignInCommand Command(Guid scopeId) =>
        new() { ScopeId = scopeId, IdToken = "a-google-id-token" };

    [UnitFact]
    public async Task GivenNoExistingGoogleUser_WhenHandlingGoogleSignIn_ThenCreatesGoogleUserFromTokenClaimsAndIssuesToken()
    {
        // Given a scope with Google sign-in on and no Google User yet (UC-25 main flow, FR-GO-09)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var (issuer, _) = TokenIssuer();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers, issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — output
        Assert.True(output.Success);
        Assert.Equal("issued-token", output.Data!.Token);
        Assert.Equal(s_tokenExpiry, output.Data.ExpiresAt);
        Assert.Contains(AuthMessages.GoogleSignInSuccessful, output.Messages);

        // Then — persisted state: every field comes from the verified token (FR-GO-05) and the row
        // is bound to the scope the sign-in named (FR-GO-06)
        var stored = (await googleUsers.GetAllAsync()).Data!.Single();
        Assert.Equal(GoogleSubject, stored.GoogleId);
        Assert.Equal(Email, stored.Email);
        Assert.Equal("Google Signer", stored.Name);
        Assert.True(stored.EmailVerified);
        Assert.Equal("https://lh3.googleusercontent.test/a/photo", stored.ProfilePictureUrl);
        Assert.Equal(scope.Id, stored.ScopeId);
        Assert.False(stored.IsDeleted);
    }

    [UnitFact]
    public async Task GivenExistingGoogleUser_WhenHandlingGoogleSignIn_ThenIssuesTokenWithoutCreatingDuplicate()
    {
        // Given the Google account already signed up in this scope (FR-GO-10)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var existing = await SeedGoogleUserAsync(googleUsers, scope);
        var (issuer, issuerMock) = TokenIssuer();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers, issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — output
        Assert.True(output.Success);
        Assert.Contains(AuthMessages.GoogleSignInSuccessful, output.Messages);

        // Then — the existing row was reused, not duplicated
        var stored = (await googleUsers.GetAllAsync()).Data!.Single();
        Assert.Equal(existing.PublicId, stored.PublicId);
        issuerMock.Verify(i => i.IssueAsync(It.Is<AuthTokenSubject>(s => s.PersonId == existing.PublicId)), Times.Once);
    }

    [UnitFact]
    public async Task GivenSignUp_WhenHandlingGoogleSignIn_ThenIssuedTokenClaimsUserRoleAndScope()
    {
        // Given a first sign-in, so the token is issued for the row just created (UC-25 step 8,
        // FR-GO-04: Google authentication never yields a ScopeAdmin or SystemAdmin)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var (issuer, issuerMock) = TokenIssuer();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers, issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        await handler.HandleAsync(Command(scope.PublicId));

        // Then — the subject carries the Google User's PublicId (NFR-15), the User role, the one
        // scope it belongs to, and no owned scopes
        var created = (await googleUsers.GetAllAsync()).Data!.Single();
        issuerMock.Verify(
            i => i.IssueAsync(It.Is<AuthTokenSubject>(s =>
                s.PersonId == created.PublicId &&
                s.RoleId == (int)Roles.User &&
                s.ScopeId == scope.PublicId &&
                s.OwnedScopeIds.Count == 0)),
            Times.Once);
    }

    [UnitFact]
    public async Task GivenTokenFailsVerification_WhenHandlingGoogleSignIn_ThenReturnsAuthenticationFailedError()
    {
        // Given a token the verifier rejects — invalid, expired, or for another audience (AF-25a)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(null), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers,
            TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.GoogleAuthenticationFailed, output.Errors);
        Assert.Empty((await googleUsers.GetAllAsync()).Data!);
    }

    [UnitFact]
    public async Task GivenScopeDoesNotExist_WhenHandlingGoogleSignIn_ThenReturnsSignInUnavailableError()
    {
        // Given a scope identifier matching nothing (AF-25b)
        var scopes = new AsyncFakeRepository<Scope, long>();
        await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers,
            TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(Guid.NewGuid()));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.GoogleSignInUnavailable, output.Errors);
        Assert.Empty((await googleUsers.GetAllAsync()).Data!);
    }

    [UnitFact]
    public async Task GivenScopeIsLogicallyDeleted_WhenHandlingGoogleSignIn_ThenReturnsSignInUnavailableError()
    {
        // Given the scope is logically deleted (AF-25b, FR-GO-13)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, isDeleted: true);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers,
            TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.GoogleSignInUnavailable, output.Errors);
    }

    [UnitFact]
    public async Task GivenScopeHasGoogleSignInDisabled_WhenHandlingGoogleSignIn_ThenReturnsSignInUnavailableError()
    {
        // Given the scope exists and is active but UC-24 left the setting off (AF-25b, FR-GO-03)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, googleSignInEnabled: false);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers,
            TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.GoogleSignInUnavailable, output.Errors);
        Assert.Empty((await googleUsers.GetAllAsync()).Data!);
    }

    [UnitFact]
    public async Task GivenEmailBelongsToAnotherGoogleUserInScope_WhenHandlingGoogleSignIn_ThenReturnsEmailAlreadyExistsError()
    {
        // Given the address is already held in this scope by a Google User with a different 'sub'
        // (AF-25c, FR-GO-07)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, googleId: "another-google-sub");
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers,
            TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — refused, and no second row was written
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.EmailAlreadyExists, output.Errors);
        Assert.Single((await googleUsers.GetAllAsync()).Data!);
    }

    [UnitFact]
    public async Task GivenEmailBelongsToUserPersonInScope_WhenHandlingGoogleSignIn_ThenReturnsEmailAlreadyExistsError()
    {
        // Given the address belongs to a password-authenticated User of the same scope — the half of
        // FR-GO-07 no database index can enforce, since it spans two tables (AF-25c)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var persons = new AsyncFakeRepository<Person, long>();
        await SeedUserPersonAsync(persons, scope, Email);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, persons, googleUsers, googleUsers, TokenIssuer().issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.EmailAlreadyExists, output.Errors);
        Assert.Empty((await googleUsers.GetAllAsync()).Data!);
    }

    [UnitFact]
    public async Task GivenEmailDiffersOnlyByCase_WhenHandlingGoogleSignIn_ThenReturnsEmailAlreadyExistsError()
    {
        // Given the address is taken in a different case — uniqueness is case-insensitive, as it is
        // when a User is created (AF-25c)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, googleId: "another-google-sub", email: Email.ToUpperInvariant());
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers,
            TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.EmailAlreadyExists, output.Errors);
    }

    [UnitFact]
    public async Task GivenSameEmailInAnotherScope_WhenHandlingGoogleSignIn_ThenCreatesGoogleUser()
    {
        // Given the address is held in a *different* scope — FR-GO-07 is scoped, so it does not
        // collide here
        var scopes = new AsyncFakeRepository<Scope, long>();
        var targetScope = await SeedScopeAsync(scopes);
        var otherScope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, otherScope, googleId: "another-google-sub");
        var persons = new AsyncFakeRepository<Person, long>();
        await SeedUserPersonAsync(persons, otherScope, Email);
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, persons, googleUsers, googleUsers, TokenIssuer().issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(targetScope.PublicId));

        // Then
        Assert.True(output.Success);
        var stored = (await googleUsers.GetAllAsync()).Data!;
        Assert.Equal(2, stored.Count());
        Assert.Single(stored, x => x.ScopeId == targetScope.Id && x.Email == Email);
    }

    [UnitFact]
    public async Task GivenExistingGoogleUserIsLogicallyDeleted_WhenHandlingGoogleSignIn_ThenReturnsAuthenticationFailedError()
    {
        // Given the account signed up before and was logically deleted since (AF-25d, FR-GO-12)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, isDeleted: true);
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers,
            TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — refused with the same message an unverifiable token gets, and no row was revived or
        // re-created
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.GoogleAuthenticationFailed, output.Errors);
        Assert.Single((await googleUsers.GetAllAsync()).Data!);
    }

    [UnitFact]
    public async Task GivenExistingGoogleUserIsRestricted_WhenHandlingGoogleSignIn_ThenOnlyASubjectRightsTokenIsIssued()
    {
        // Given the account's processing is restricted (NFR-24), and the stored flag disagrees with
        // the token — which must not be written back, since that would be processing the record
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var googleUser = await SeedGoogleUserAsync(googleUsers, scope, emailVerified: false);
        googleUser.ProcessingRestrictedAt = DateTime.UtcNow;
        var (issuer, issuerMock) = TokenIssuer();
        issuerMock
            .Setup(i => i.IssueSubjectRightsOnlyAsync(googleUser.PublicId, (int)Roles.User, null))
            .ReturnsAsync(new AuthToken("rights-only-token", s_tokenExpiry));
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: true)), scopes, new AsyncFakeRepository<Person, long>(), googleUsers,
            googleUsers, issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — a subject-rights-only token, never a full one, and the row untouched
        Assert.True(output.Success);
        Assert.Equal("rights-only-token", output.Data!.Token);
        Assert.True(output.Data.ProcessingRestricted);
        Assert.Contains(AuthMessages.SubjectRightsOnlySignIn, output.Messages);
        issuerMock.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
        Assert.False(googleUser.EmailVerified);
    }

    [UnitFact]
    public async Task GivenExistingGoogleUserIsRestrictedAndSuspended_WhenHandlingGoogleSignIn_ThenOnlyASubjectRightsTokenIsIssued()
    {
        // Given — a suspended subject keeps their rights until anonymised (UC-41, UC-44)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var googleUser = await SeedGoogleUserAsync(googleUsers, scope, isDeleted: true);
        googleUser.ProcessingRestrictedAt = DateTime.UtcNow;
        var (issuer, issuerMock) = TokenIssuer();
        issuerMock
            .Setup(i => i.IssueSubjectRightsOnlyAsync(googleUser.PublicId, (int)Roles.User, null))
            .ReturnsAsync(new AuthToken("rights-only-token", s_tokenExpiry));
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers, issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.ProcessingRestricted);
        issuerMock.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenExistingGoogleUserIsAnonymised_WhenHandlingGoogleSignIn_ThenReturnsAuthenticationFailedError()
    {
        // Given — NFR-20: nobody's any more
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var googleUser = await SeedGoogleUserAsync(googleUsers, scope, isDeleted: true);
        googleUser.AnonymisedAt = DateTime.UtcNow;
        googleUser.ProcessingRestrictedAt = DateTime.UtcNow;
        var (issuer, issuerMock) = TokenIssuer();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers, issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.GoogleAuthenticationFailed, output.Errors);
        issuerMock.Verify(i => i.IssueSubjectRightsOnlyAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid?>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenSameGoogleIdInAnotherScope_WhenHandlingGoogleSignIn_ThenCreatesSeparateGoogleUser()
    {
        // Given the same Google account already signed up in a different scope — FR-GO-06/08 make a
        // Google User single-scope, so signing in to a second scope registers a second account
        var scopes = new AsyncFakeRepository<Scope, long>();
        var targetScope = await SeedScopeAsync(scopes);
        var otherScope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var existing = await SeedGoogleUserAsync(googleUsers, otherScope);
        var (issuer, issuerMock) = TokenIssuer();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers, issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(targetScope.PublicId));

        // Then — a second row, and a token claiming the new one and the target scope
        Assert.True(output.Success);
        var stored = (await googleUsers.GetAllAsync()).Data!;
        Assert.Equal(2, stored.Count());
        var created = stored.Single(x => x.ScopeId == targetScope.Id);
        Assert.NotEqual(existing.PublicId, created.PublicId);
        issuerMock.Verify(
            i => i.IssueAsync(It.Is<AuthTokenSubject>(s =>
                s.PersonId == created.PublicId && s.ScopeId == targetScope.PublicId)),
            Times.Once);
    }

    [UnitFact]
    public async Task GivenTokenWithoutNameOrPicture_WhenHandlingGoogleSignIn_ThenCreatesGoogleUserWithEmptyName()
    {
        // Given a token whose issuer withheld the profile claims — the account is still created, with
        // the optional fields left empty (FR-GO-05)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(name: null, pictureUrl: null)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.True(output.Success);
        var stored = (await googleUsers.GetAllAsync()).Data!.Single();
        Assert.Equal(string.Empty, stored.Name);
        Assert.Null(stored.ProfilePictureUrl);
    }

    [UnitFact]
    public async Task GivenPayloadReportsVerifiedAddress_WhenHandlingGoogleSignIn_ThenOutputReportsEmailVerifiedTrue()
    {
        // Given Google asserting the address is verified (FR-EV-05)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: true)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.EmailVerified);
    }

    [UnitFact]
    public async Task GivenPayloadReportsUnverifiedAddress_WhenAnExistingGoogleUserSignsIn_ThenOutputReportsEmailVerifiedFalse()
    {
        // Given Google asserting the address is not verified — email_verified can be false — for a
        // Google User that already exists: sign-in is not gated on the claim, only sign-up is
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, emailVerified: false);
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: false)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.False(output.Data!.EmailVerified);
    }

    [UnitFact]
    public async Task GivenStoredValueDisagreesWithPayload_WhenHandlingGoogleSignIn_ThenOutputReportsThePayload()
    {
        // Given a returning Google User stored as unverified whose token now says verified: the
        // token just verified in this request is the fresher truth (design: source of the value)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, emailVerified: false);
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: true)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.EmailVerified);
    }

    [UnitFact]
    public async Task GivenStoredValueIsStale_WhenHandlingGoogleSignIn_ThenStoredValueIsRefreshedFromTheToken()
    {
        // Given a returning Google User stored as unverified whose address has since been verified
        // at Google: FR-GO-10 must not leave the row stale forever (FR-GO-19)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, emailVerified: false);
        // Counted at the targeted write (#205): the fake holds entity references, so a bare in-memory
        // assignment would satisfy a GetAllAsync() assertion whether or not the row was ever written.
        // Counting the write is the only way this test can fail if the write goes away.
        var writes = 0;
        var atomicWrites = new InMemoryAtomicWrites { BeforeGoogleUserWrite = _ => writes++ };
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: true)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, atomicWrites, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — the sign-in succeeded and the row was written back carrying Google's value
        Assert.True(output.Success);
        Assert.Equal(1, writes);
        Assert.True((await googleUsers.GetAllAsync()).Data!.Single().EmailVerified);
    }

    [UnitFact]
    public async Task GivenGoogleRevokedVerification_WhenHandlingGoogleSignIn_ThenStoredValueIsRefreshedToFalse()
    {
        // Given the refresh running in the other direction too — the rule is "match the token",
        // not "only ever turn the flag on"
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, emailVerified: true);
        var writes = 0;
        var atomicWrites = new InMemoryAtomicWrites { BeforeGoogleUserWrite = _ => writes++ };
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: false)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, atomicWrites, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — written back, in the other direction
        Assert.True(output.Success);
        Assert.Equal(1, writes);
        Assert.False((await googleUsers.GetAllAsync()).Data!.Single().EmailVerified);
    }

    [UnitFact]
    public async Task GivenStoredValueAlreadyAgrees_WhenHandlingGoogleSignIn_ThenNoUpdateIsWritten()
    {
        // Given a row already matching the token: the ordinary sign-in path stays read-only
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, emailVerified: true);
        var writes = 0;
        var atomicWrites = new InMemoryAtomicWrites { BeforeGoogleUserWrite = _ => writes++ };
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: true)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, atomicWrites, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.Equal(0, writes);
    }

    [UnitFact]
    public async Task GivenTokenOmitsEmailVerifiedClaim_WhenHandlingGoogleSignIn_ThenStoredVerifiedValueIsKeptAndReported()
    {
        // Given a returning Google User stored as verified whose client obtained a token without the
        // email scope, so it carries no email_verified claim at all: silence is not an assertion
        // that the address is unverified, so FR-GO-19's refresh must leave the row alone
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, emailVerified: true);
        var writes = 0;
        var atomicWrites = new InMemoryAtomicWrites { BeforeGoogleUserWrite = _ => writes++ };
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: null)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, atomicWrites, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — nothing written, and the caller is told what is stored rather than a downgrade
        Assert.True(output.Success);
        Assert.True(output.Data!.EmailVerified);
        Assert.Equal(0, writes);
        var stored = (await googleUsers.GetAllAsync()).Data!.Single();
        Assert.True(stored.EmailVerified);
    }

    // AF-25a: a first sign-up needs an email claim to create the account from.

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GivenASignUpTokenWithoutAnEmailClaim_WhenHandlingGoogleSignIn_ThenAuthenticationFailedAndNothingIsCreated(
        string? email)
    {
        // Given a first sign-in whose token carries no usable email, as when it was issued without the scope
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var (issuer, issuerMock) = TokenIssuer();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(email: email!)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then AF-25a's answer, not an unhandled exception
        Assert.False(output.Success);
        Assert.Equal([AuthMessages.GoogleAuthenticationFailed], output.Errors);
        Assert.Empty((await googleUsers.GetAllAsync()).Data!);
        issuerMock.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    // AF-25f (FR-GO-07): a sign-up needs an address Google vouches for.

    [UnitTheory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task GivenASignUpTokenWhoseAddressIsNotVerified_WhenHandlingGoogleSignIn_ThenRefusedAndNothingIsCreated(
        bool? emailVerified)
    {
        // Given a first sign-in with email_verified false, or absent — absence proves nothing
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var (issuer, issuerMock) = TokenIssuer();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: emailVerified)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Equal([AuthMessages.GoogleEmailNotVerified], output.Errors);
        Assert.Empty((await googleUsers.GetAllAsync()).Data!);
        issuerMock.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenAnUnverifiedSignUpTokenForATakenAddress_WhenHandlingGoogleSignIn_ThenItIsNotToldTheAddressIsTaken()
    {
        // Given the address held by a User person of the scope, and a token Google does not vouch for
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var persons = new AsyncFakeRepository<Person, long>();
        await SeedUserPersonAsync(persons, scope, Email);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: false)), scopes, persons, googleUsers, googleUsers,
            TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — the same answer a free address gets, not AF-25c's
        Assert.Equal([AuthMessages.GoogleEmailNotVerified], output.Errors);
    }

    [UnitFact]
    public async Task GivenAnExistingGoogleUserAndATokenWithoutTheClaim_WhenHandlingGoogleSignIn_ThenSignedIn()
    {
        // Given — FR-GO-07's gate is on creating a Google User, not on signing one in
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope, emailVerified: false);
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(emailVerified: null)), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.Contains(AuthMessages.GoogleSignInSuccessful, output.Messages);
    }

    // AF-25g (FR-GO-20): a nonce the caller sends binds the token to this sign-in.

    private static GoogleSignInCommand Command(Guid scopeId, string? nonce) =>
        new() { ScopeId = scopeId, IdToken = "a-google-id-token", Nonce = nonce };

    [UnitFact]
    public async Task GivenANonceTheTokenCarries_WhenHandlingGoogleSignIn_ThenSignedIn()
    {
        // Given
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload() with { Nonce = "n-0123456789" }), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, nonce: "n-0123456789"));

        // Then
        Assert.True(output.Success);
    }

    [UnitTheory]
    [InlineData("n-other")]
    [InlineData("N-0123456789")]
    [InlineData(null)]
    public async Task GivenANonceTheTokenDoesNotCarry_WhenHandlingGoogleSignIn_ThenRefusedAsAnUnverifiableToken(
        string? tokenNonce)
    {
        // Given a different nonce, one differing only in case, or none at all on the token
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope);
        var (issuer, issuerMock) = TokenIssuer();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload() with { Nonce = tokenNonce }), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, nonce: "n-0123456789"));

        // Then
        Assert.False(output.Success);
        Assert.Equal([AuthMessages.GoogleAuthenticationFailed], output.Errors);
        issuerMock.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenAWrongNonceForAScopeWithoutGoogleSignIn_WhenHandlingGoogleSignIn_ThenTheTokenIsRefusedFirst()
    {
        // Given — like AF-25a, the nonce is part of the token check, made before the scope is read
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, googleSignInEnabled: false);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload() with { Nonce = "n-other" }), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, nonce: "n-0123456789"));

        // Then
        Assert.Equal([AuthMessages.GoogleAuthenticationFailed], output.Errors);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GivenNoNonce_WhenTheTokenCarriesOne_ThenNothingIsComparedAndSignedIn(string? nonce)
    {
        // Given a request that sends no nonce, or an empty one: behaviour as before FR-GO-20
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload() with { Nonce = "n-0123456789" }), scopes, new AsyncFakeRepository<Person, long>(),
            googleUsers, googleUsers, TokenIssuer().issuer, InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, nonce));

        // Then
        Assert.True(output.Success);
    }

    [UnitFact]
    public async Task GivenATokenAlreadyUsed_WhenSigningInAgain_ThenRefusedAsAnInvalidTokenAndNothingIsCreated()
    {
        // Given (FR-GO-21) a token that has signed somebody up once
        var scopes = new AsyncFakeRepository<Scope, long>();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var scope = await SeedScopeAsync(scopes);
        var (issuer, issuerMock) = TokenIssuer();
        var atomicWrites = new InMemoryAtomicWrites { GoogleIdTokenUses = new HashSet<string>() };
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers, issuer,
            atomicWrites, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);
        Assert.True((await handler.HandleAsync(Command(scope.PublicId))).Success);
        var created = (await googleUsers.GetAllAsync()).Data!.Count();
        issuerMock.Invocations.Clear();

        // When the same token is presented again
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Equal([AuthMessages.GoogleAuthenticationFailed], output.Errors);
        Assert.Equal(created, (await googleUsers.GetAllAsync()).Data!.Count());
        issuerMock.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenTwoTokensSharingAnId_WhenBothArePresented_ThenTheSecondIsRefused()
    {
        // Given two different token strings that carry the same jti: the jti is what identifies a token
        var scopes = new AsyncFakeRepository<Scope, long>();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var scope = await SeedScopeAsync(scopes);
        var atomicWrites = new InMemoryAtomicWrites { GoogleIdTokenUses = new HashSet<string>() };
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(tokenId: "shared-jti")), scopes, new AsyncFakeRepository<Person, long>(), googleUsers,
            googleUsers, TokenIssuer().issuer, atomicWrites, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var first = await handler.HandleAsync(new GoogleSignInCommand { ScopeId = scope.PublicId, IdToken = "token-a" });
        var second = await handler.HandleAsync(new GoogleSignInCommand { ScopeId = scope.PublicId, IdToken = "token-b" });

        // Then
        Assert.True(first.Success);
        Assert.Equal([AuthMessages.GoogleAuthenticationFailed], second.Errors);
    }

    [UnitFact]
    public async Task GivenTokensWithoutAnId_WhenPresented_ThenEachIsKnownByItsSignedPart()
    {
        // Given tokens carrying no jti, which fall back to a digest of their signed part
        var scopes = new AsyncFakeRepository<Scope, long>();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var scope = await SeedScopeAsync(scopes);
        var atomicWrites = new InMemoryAtomicWrites { GoogleIdTokenUses = new HashSet<string>() };
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload(tokenId: null)), scopes, new AsyncFakeRepository<Person, long>(), googleUsers,
            googleUsers, TokenIssuer().issuer, atomicWrites, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var first = await handler.HandleAsync(
            new GoogleSignInCommand { ScopeId = scope.PublicId, IdToken = "header.payload-a.signature" });
        var other = await handler.HandleAsync(
            new GoogleSignInCommand { ScopeId = scope.PublicId, IdToken = "header.payload-b.signature" });
        var replay = await handler.HandleAsync(
            new GoogleSignInCommand { ScopeId = scope.PublicId, IdToken = "header.payload-a.signaturf" });

        // Then — the replay differs only in its signature segment, and is refused
        Assert.True(first.Success);
        Assert.True(other.Success);
        Assert.Equal([AuthMessages.GoogleAuthenticationFailed], replay.Errors);
        Assert.Contains(GoogleIdTokenUse.KeyOf(null, "header.payload-a.signature"), atomicWrites.GoogleIdTokenUses);
    }

    [UnitFact]
    public async Task GivenANonceMismatch_WhenSigningIn_ThenTheTokenIsNotSpent()
    {
        // Given a token refused for another sign-in attempt's nonce (AF-25g)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var scope = await SeedScopeAsync(scopes);
        var atomicWrites = new InMemoryAtomicWrites { GoogleIdTokenUses = new HashSet<string>() };
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers,
            TokenIssuer().issuer, atomicWrites, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(
            new GoogleSignInCommand { ScopeId = scope.PublicId, IdToken = "a-google-id-token", Nonce = "other" });

        // Then nothing is recorded: only an accepted token is spent
        Assert.False(output.Success);
        Assert.Empty(atomicWrites.GoogleIdTokenUses!);
    }

    // Registration mode (FR-RI-23, UC-25 step 6, AF-25h, AF-25i)

    /// <summary>One scope in <c>Mode</c>, its stores, and a handler whose redemption reads <c>Invitations</c>.</summary>
    private sealed record ModeWorld(
        Scope Scope,
        AsyncFakeRepository<GoogleUser, long> GoogleUsers,
        AsyncFakeRepository<Person, long> Persons,
        AsyncFakeRepository<RegistrationInvitation, long> Invitations,
        InMemoryWriteTransactions Transactions,
        InMemoryInvariantLocks Locks,
        Mock<IAuthTokenIssuer> Issuer,
        GoogleSignInCommandHandler Handler);

    /// <param name="mode">The scope's registration mode.</param>
    /// <param name="payload">What Google vouches for; omitted, <see cref="Payload" />'s.</param>
    /// <param name="limits">The customer's limits; omitted, none.</param>
    /// <param name="onScopeLock">
    ///     What another request committed to the scope while the sign-up waited for its lock (#391): it is handed the
    ///     scope and its store as the lock is taken.
    /// </param>
    private static async Task<ModeWorld> ModeWorldAsync(
        RegistrationModes mode, GoogleIdTokenPayload? payload = null, ICustomerLimits? limits = null,
        Func<AsyncFakeRepository<Scope, long>, Scope, Task>? onScopeLock = null)
    {
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, mode: mode);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var persons = new AsyncFakeRepository<Person, long>();
        var invitations = new AsyncFakeRepository<RegistrationInvitation, long>();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks
        {
            OnLock = onScopeLock is null ? null : () => onScopeLock(scopes, scope)
        };
        var (issuer, issuerMock) = TokenIssuer();

        // One transactions service and one set of locks, the handler's and its redemption's, as the API wires them.
        var handler = new GoogleSignInCommandHandler(
            Verifier(payload ?? Payload()), scopes, persons, googleUsers, googleUsers, issuer,
            InMemoryAtomicWrites.Instance,
            new InvitationRedemption(new InMemoryRegistrationInvitations(invitations), transactions, locks),
            limits ?? NoCustomerLimits.Instance, transactions, locks);

        return new ModeWorld(scope, googleUsers, persons, invitations, transactions, locks, issuerMock, handler);
    }

    /// <summary>An open invitation to <paramref name="email" /> in the world's scope, and the code it mailed.</summary>
    private static async Task<(RegistrationInvitation Invitation, string Code)> InviteAsync(
        ModeWorld world, string email = Email)
    {
        var code = InvitationCode.New();
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = world.Scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = email,
            CodeHash = code.Hash,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        await world.Invitations.CreateAsync(invitation);

        return (invitation, code.Display);
    }

    private static GoogleSignInCommand CommandWithCode(Guid scopeId, string? invitationCode) =>
        new() { ScopeId = scopeId, IdToken = "a-google-id-token", InvitationCode = invitationCode };

    private static async Task<int> GoogleUserCountAsync(ModeWorld world) =>
        (await world.GoogleUsers.GetAllAsync()).Data!.Count();

    private static void AssertNeitherSpentNorCharged(RegistrationInvitation invitation)
    {
        Assert.Null(invitation.UsedAt);
        Assert.Null(invitation.RegisteredGoogleUserPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    [UnitFact]
    public async Task GivenInviteOnlyAndNoCode_WhenANewGoogleUserSignsIn_ThenForbidden()
    {
        // Given (AF-25h) an invite-only scope and a Google account it has never seen
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly);

        // When
        var output = await world.Handler.HandleAsync(Command(world.Scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Equal([AuthMessages.RegistrationByInvitationOnly], output.Errors);
        Assert.Equal(0, await GoogleUserCountAsync(world));
        world.Issuer.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GivenInviteOnlyAndABlankCode_WhenANewGoogleUserSignsIn_ThenForbiddenAsWithoutACode(string code)
    {
        // Given a sign-up form that sent the code field empty: no code, not a wrong one
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly);

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, code));

        // Then
        Assert.Equal([AuthMessages.RegistrationByInvitationOnly], output.Errors);
        Assert.Equal(0, await GoogleUserCountAsync(world));
    }

    [UnitFact]
    public async Task GivenInviteOnlyAndAValidCode_WhenANewGoogleUserSignsIn_ThenCreatedAndCodeSpentWithGoogleUserId()
    {
        // Given (FR-RI-23) an invitation to the Google account's address, typed in lower case
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly);
        var (invitation, code) = await InviteAsync(world);

        // When
        var output = await world.Handler.HandleAsync(
            CommandWithCode(world.Scope.PublicId, code.ToLowerInvariant()));

        // Then — signed up and in
        Assert.True(output.Success);
        Assert.Contains(AuthMessages.GoogleSignInSuccessful, output.Messages);
        var created = Assert.Single((await world.GoogleUsers.GetAllAsync()).Data!);
        Assert.Equal(Email, created.Email);
        Assert.Equal(world.Scope.Id, created.ScopeId);
        world.Issuer.Verify(
            i => i.IssueAsync(It.Is<AuthTokenSubject>(s => s.PersonId == created.PublicId)), Times.Once);

        // Then — the code is spent for that Google User, in the transaction that created it (FR-RI-10)
        Assert.NotNull(invitation.UsedAt);
        Assert.Equal(created.PublicId, invitation.RegisteredGoogleUserPublicId);
        Assert.Null(invitation.RegisteredPersonPublicId);
        Assert.Equal(1, world.Transactions.Committed);

        // Then — the anonymous request's audit entry names the Google User it created (NFR-09)
        Assert.Equal(created.PublicId, output.Data!.AuditTargetId());
    }

    [UnitFact]
    public async Task GivenInviteOnlyAndACodeForAnotherAddress_WhenSigningIn_ThenInvalidAndCharged()
    {
        // Given (FR-RI-11) a code mailed to somebody else
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly);
        var (invitation, code) = await InviteAsync(world, "somebody-else@test.local");

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, code));

        // Then — answered as any invalid code, after one wrong-address attempt was charged
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Equal(1, invitation.FailedAttempts);
        Assert.Null(invitation.UsedAt);
        Assert.Equal(0, await GoogleUserCountAsync(world));
        Assert.Equal(0, world.Transactions.Begun);
    }

    [UnitFact]
    public async Task GivenInviteOnlyAndAnUnknownCode_WhenSigningIn_ThenInvalid()
    {
        // Given a code no invitation was sent with
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly);

        // When
        var output = await world.Handler.HandleAsync(
            CommandWithCode(world.Scope.PublicId, InvitationCode.New().Display));

        // Then
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Equal(0, await GoogleUserCountAsync(world));
    }

    [UnitFact]
    public async Task GivenOpenWithInvitesAndNoCode_WhenSigningIn_ThenCreated()
    {
        // Given a scope open to anyone, that also takes invitations
        var world = await ModeWorldAsync(RegistrationModes.OpenWithInvites);

        // When
        var output = await world.Handler.HandleAsync(Command(world.Scope.PublicId));

        // Then
        Assert.True(output.Success);
        var created = Assert.Single((await world.GoogleUsers.GetAllAsync()).Data!);
        Assert.Equal(created.PublicId, output.Data!.AuditTargetId());
    }

    [UnitFact]
    public async Task GivenOpenWithInvitesAndAValidCode_WhenSigningIn_ThenCreatedAndCodeSpent()
    {
        // Given an optional code that is given anyway, so the owner's list shows it used (FR-RI-23)
        var world = await ModeWorldAsync(RegistrationModes.OpenWithInvites);
        var (invitation, code) = await InviteAsync(world);

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, code));

        // Then
        Assert.True(output.Success);
        var created = Assert.Single((await world.GoogleUsers.GetAllAsync()).Data!);
        Assert.Equal(created.PublicId, invitation.RegisteredGoogleUserPublicId);
        Assert.NotNull(invitation.UsedAt);
    }

    [UnitFact]
    public async Task GivenOpenWithInvitesAndAnInvalidCode_WhenSigningIn_ThenInvalidRatherThanCreatedWithoutIt()
    {
        // Given a code that is optional here, but given and wrong
        var world = await ModeWorldAsync(RegistrationModes.OpenWithInvites);

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, "not-a-code"));

        // Then — a code typed in is checked, never dropped
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Equal(0, await GoogleUserCountAsync(world));
    }

    [UnitFact]
    public async Task GivenOpenWithoutInvitesAndACode_WhenSigningIn_ThenInvalid()
    {
        // Given (AF-25i) a scope that takes no invitations, and a code that would be valid otherwise
        var world = await ModeWorldAsync(RegistrationModes.OpenWithoutInvites);
        var (invitation, code) = await InviteAsync(world);

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, code));

        // Then — refused before the code is looked at
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Equal(0, await GoogleUserCountAsync(world));
        AssertNeitherSpentNorCharged(invitation);
    }

    [UnitFact]
    public async Task GivenOpenWithoutInvitesAndNoCode_WhenSigningIn_ThenCreatedAndNamedForTheAudit()
    {
        // Given the codeless sign-up UC-25 always had
        var world = await ModeWorldAsync(RegistrationModes.OpenWithoutInvites);

        // When
        var output = await world.Handler.HandleAsync(Command(world.Scope.PublicId));

        // Then
        Assert.True(output.Success);
        var created = Assert.Single((await world.GoogleUsers.GetAllAsync()).Data!);
        Assert.Equal(created.PublicId, output.Data!.AuditTargetId());
    }

    [UnitFact]
    public async Task GivenAnExistingGoogleUserInAnInviteOnlyScope_WhenSigningInWithoutCode_ThenSignedIn()
    {
        // Given a Google User who signed up before the scope went invite-only
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly);
        var existing = await SeedGoogleUserAsync(world.GoogleUsers, world.Scope);

        // When
        var output = await world.Handler.HandleAsync(Command(world.Scope.PublicId));

        // Then — signed in, and the audit entry keeps naming no target, as before
        Assert.True(output.Success);
        Assert.Contains(AuthMessages.GoogleSignInSuccessful, output.Messages);
        Assert.Equal(existing.PublicId, Assert.Single((await world.GoogleUsers.GetAllAsync()).Data!).PublicId);
        Assert.Null(output.Data!.AuditTargetId());
    }

    [UnitFact]
    public async Task GivenAnExistingGoogleUserAndACodeForAnotherAddress_WhenSigningIn_ThenSignedInAndTheCodeIsIgnored()
    {
        // Given (UC-25 step 7) an existing Google User who also sends a code that is not theirs
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly);
        await SeedGoogleUserAsync(world.GoogleUsers, world.Scope);
        var (invitation, code) = await InviteAsync(world, "somebody-else@test.local");

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, code));

        // Then — the code is neither checked nor spent, so nothing is charged either
        Assert.True(output.Success);
        AssertNeitherSpentNorCharged(invitation);
    }

    [UnitFact]
    public async Task GivenAnExistingGoogleUserInAnOpenWithoutInvitesScope_WhenSigningInWithACode_ThenSignedIn()
    {
        // Given a scope that would refuse a code to a sign-up
        var world = await ModeWorldAsync(RegistrationModes.OpenWithoutInvites);
        await SeedGoogleUserAsync(world.GoogleUsers, world.Scope);

        // When
        var output = await world.Handler.HandleAsync(
            CommandWithCode(world.Scope.PublicId, InvitationCode.New().Display));

        // Then
        Assert.True(output.Success);
    }

    [UnitFact]
    public async Task GivenInviteOnlyAndAnUnverifiedEmail_WhenSigningInWithoutCode_ThenTheUnverifiedEmailIsRefusedFirst()
    {
        // Given (AF-25f before AF-25h) a token whose address Google does not vouch for
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly, Payload(emailVerified: false));

        // When
        var output = await world.Handler.HandleAsync(Command(world.Scope.PublicId));

        // Then
        Assert.Equal([AuthMessages.GoogleEmailNotVerified], output.Errors);
    }

    [UnitFact]
    public async Task GivenAnUnverifiedEmailAndAValidCode_WhenSigningIn_ThenRefusedAndTheCodeIsUntouched()
    {
        // Given (AF-25f) a valid code, presented with a token whose address is unproven
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly, Payload(emailVerified: false));
        var (invitation, code) = await InviteAsync(world);

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, code));

        // Then — the code is not looked at, so it stays open for a verified attempt
        Assert.Equal([AuthMessages.GoogleEmailNotVerified], output.Errors);
        AssertNeitherSpentNorCharged(invitation);
    }

    [UnitFact]
    public async Task GivenAValidCodeForAnAddressAUserHolds_WhenSigningIn_ThenConflictAndTheCodeIsNotSpent()
    {
        // Given (AF-25c) an invitation to an address a User person of the scope already holds
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly);
        await SeedUserPersonAsync(world.Persons, world.Scope, Email);
        var (invitation, code) = await InviteAsync(world);

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, code));

        // Then
        Assert.Equal([AuthMessages.EmailAlreadyExists], output.Errors);
        Assert.Equal(0, await GoogleUserCountAsync(world));
        AssertNeitherSpentNorCharged(invitation);
        Assert.Equal(0, world.Transactions.Committed);
    }

    [UnitFact]
    public async Task GivenAnInvalidCodeForAnAddressAlreadyTaken_WhenSigningIn_ThenTheCodeIsRefusedFirst()
    {
        // Given (AF-25i before AF-25c) an address already held in the scope, and a code that is no code
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly);
        await SeedUserPersonAsync(world.Persons, world.Scope, Email);

        // When
        var output = await world.Handler.HandleAsync(
            CommandWithCode(world.Scope.PublicId, InvitationCode.New().Display));

        // Then
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
    }

    // FR-BI-22 (AF-25k): a scope billed to a Suspended account signs nobody in, and takes no sign-up.

    private static async Task<Scope> SeedSuspendedScopeAsync(AsyncFakeRepository<Scope, long> scopes)
    {
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = $"scope-{Guid.NewGuid():N}",
            GoogleSignInEnabled = true,
            RegistrationMode = RegistrationModes.OpenWithoutInvites,
            CustomerAccountId = 7,
            CustomerAccount = new CustomerAccount { Id = 7, PersonId = 999, Status = CustomerAccountStatuses.Suspended }
        };

        await scopes.CreateAsync(scope);

        return scope;
    }

    [UnitFact]
    public async Task GivenAGoogleUserInASuspendedScope_WhenSigningIn_Then402AppUnavailable()
    {
        // Given
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedSuspendedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await SeedGoogleUserAsync(googleUsers, scope);
        var (issuer, issuerMock) = TokenIssuer();
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers, issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, NoCustomerLimits.Instance,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.Equal([CustomerAccountMessages.AppUnavailable], output.Errors);
        issuerMock.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenANewGoogleSignUpInASuspendedScope_WhenSigningIn_Then402BeforeTheLimitsAreChecked()
    {
        // Given — limits that would answer the owner-facing refusal, were they asked
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedSuspendedScopeAsync(scopes);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var (issuer, issuerMock) = TokenIssuer();
        var limits = new Mock<ICustomerLimits>();
        limits.Setup(l => l.CheckNewUserAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(LimitRefusal.Suspended);
        var handler = new GoogleSignInCommandHandler(
            Verifier(Payload()), scopes, new AsyncFakeRepository<Person, long>(), googleUsers, googleUsers, issuer,
            InMemoryAtomicWrites.Instance, s_noInvitations, limits.Object,
            InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then — nothing created, no token, and the limits never asked
        Assert.Equal([CustomerAccountMessages.AppUnavailable], output.Errors);
        Assert.Empty((await googleUsers.GetAllAsync()).Data!);
        issuerMock.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
        limits.Verify(l => l.CheckNewUserAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // The race behind AF-25k: the scope's account is suspended after the sign-in read it live, so the limits, asked
    // later, answer Suspended. The end user is told what AF-25k tells them, never the owner-facing refusal.

    private static ICustomerLimits LimitsAnsweringSuspended()
    {
        var limits = new Mock<ICustomerLimits>();
        limits.Setup(l => l.CheckNewUserAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(LimitRefusal.Suspended);

        return limits.Object;
    }

    [UnitFact]
    public async Task GivenAScopeSuspendedAfterAF25kWasChecked_WhenACodelessSignUpReachesTheLimits_Then402AndNothingCreated()
    {
        // Given — an open scope read live, whose limits then answer Suspended
        var world = await ModeWorldAsync(RegistrationModes.OpenWithoutInvites, limits: LimitsAnsweringSuspended());

        // When
        var output = await world.Handler.HandleAsync(Command(world.Scope.PublicId));

        // Then
        Assert.Equal([CustomerAccountMessages.AppUnavailable], output.Errors);
        Assert.Equal(0, await GoogleUserCountAsync(world));
        world.Issuer.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenAScopeSuspendedAfterAF25kWasChecked_WhenASignUpWithACodeReachesTheLimits_Then402AndTheCodeIsNotSpent()
    {
        // Given — an invite-only scope read live, a valid code, and limits that then answer Suspended
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly, limits: LimitsAnsweringSuspended());
        var (invitation, code) = await InviteAsync(world);

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, code));

        // Then — refused as AF-25k refuses, nothing created, the code neither spent nor charged
        Assert.Equal([CustomerAccountMessages.AppUnavailable], output.Errors);
        Assert.Equal(0, await GoogleUserCountAsync(world));
        AssertNeitherSpentNorCharged(invitation);
        world.Issuer.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    // The scope's lock (#391): a sign-up creates a member of the scope, as UC-06, UC-47 and UC-68 do (#384), so it
    // takes the lock a deletion of the scope holds and reads the scope again under it. A sign-in creates nobody.

    /// <summary>What a deletion of the scope committed while the sign-up waited for the scope's lock.</summary>
    private static Func<AsyncFakeRepository<Scope, long>, Scope, Task> Deletion(bool hardDeleted) =>
        async (scopes, scope) =>
        {
            if (hardDeleted)
            {
                await scopes.DeleteAsync(scope);
            }
            else
            {
                scope.IsDeleted = true;
            }
        };

    [UnitFact]
    public async Task GivenASignUpWithoutACode_WhenSigningIn_ThenTheScopeIsLockedBeforeTheGoogleUserIsWrittenAndTheCreationCommitted()
    {
        // Given an open scope, and a look at its Google Users as the scope's lock is taken
        var storedAtLock = -1;
        ModeWorld? world = null;
        world = await ModeWorldAsync(RegistrationModes.OpenWithoutInvites, onScopeLock: (_, _) =>
        {
            storedAtLock = world!.GoogleUsers.Query().Count();

            return Task.CompletedTask;
        });

        // When
        var output = await world.Handler.HandleAsync(Command(world.Scope.PublicId));

        // Then the scope's lock was taken, alone and before the Google User was written, in one committed
        // transaction: a deletion of the scope runs wholly before the sign-up or wholly after it
        Assert.True(output.Success);
        Assert.Equal([world.Scope.Id], Assert.Single(world.Locks.ScopeLocks));
        Assert.Equal(0, world.Locks.SystemAdminLocks);
        Assert.Equal(0, storedAtLock);
        Assert.Equal(1, world.Transactions.Begun);
        Assert.Equal(1, world.Transactions.Committed);
        Assert.Equal(1, await GoogleUserCountAsync(world));
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheScopeDeletedWhileWaitingForItsLock_WhenSigningUpWithoutACode_ThenSignInUnavailableAndNobodyIsCreated(
        bool hardDeleted)
    {
        // Given an open scope found live, and deleted by the request that held its lock: logically (UC-04) or for
        // good (UC-05)
        var world = await ModeWorldAsync(RegistrationModes.OpenWithoutInvites, onScopeLock: Deletion(hardDeleted));

        // When
        var output = await world.Handler.HandleAsync(Command(world.Scope.PublicId));

        // Then AF-25b, decided on the scope as it stands under the lock: no Google User, no token, nothing committed
        Assert.Equal([AuthMessages.GoogleSignInUnavailable], output.Errors);
        Assert.Null(output.Data);
        Assert.Equal([world.Scope.Id], Assert.Single(world.Locks.ScopeLocks));
        Assert.Equal(0, await GoogleUserCountAsync(world));
        Assert.Equal(0, world.Transactions.Committed);
        Assert.Equal(1, world.Transactions.RolledBack);
        world.Issuer.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheScopeDeletedWhileWaitingForItsLock_WhenSigningUpWithACode_ThenSignInUnavailableAndTheCodeIsNotSpent(
        bool hardDeleted)
    {
        // Given an invite-only scope found live and its code claimed, and the scope deleted by the request that held
        // its lock: logically (UC-04) or for good (UC-05)
        var world = await ModeWorldAsync(RegistrationModes.InviteOnly, onScopeLock: Deletion(hardDeleted));
        var (invitation, code) = await InviteAsync(world);

        // When
        var output = await world.Handler.HandleAsync(CommandWithCode(world.Scope.PublicId, code));

        // Then AF-25b, decided on the scope as it stands under the lock the redemption took: no Google User, no
        // token, and the code neither spent nor charged
        Assert.Equal([AuthMessages.GoogleSignInUnavailable], output.Errors);
        Assert.Null(output.Data);
        Assert.Equal([world.Scope.Id], Assert.Single(world.Locks.ScopeLocks));
        Assert.Equal(0, await GoogleUserCountAsync(world));
        AssertNeitherSpentNorCharged(invitation);
        Assert.Equal(0, world.Transactions.Committed);
        world.Issuer.Verify(i => i.IssueAsync(It.IsAny<AuthTokenSubject>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenAReturningGoogleUser_WhenSigningIn_ThenNoLockIsTakenAndNoTransactionOpened()
    {
        // Given the Google account already signed up in this scope: nobody is created, so a deletion of the scope
        // has nothing new to find
        var world = await ModeWorldAsync(RegistrationModes.OpenWithoutInvites);
        await SeedGoogleUserAsync(world.GoogleUsers, world.Scope);

        // When
        var output = await world.Handler.HandleAsync(Command(world.Scope.PublicId));

        // Then they are signed in without the scope's lock, which would queue every sign-in of a scope behind
        // whichever request holds it
        Assert.True(output.Success);
        Assert.Empty(world.Locks.ScopeLocks);
        Assert.Equal(0, world.Transactions.Begun);
    }
}
