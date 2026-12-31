using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using ArturRios.Util.WebApi.Security.Authentication;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/auth/google (UC-25, FR-GO-03…FR-GO-13): both halves of the main
// flow with assertions on the persisted Google User and the issued token's claims, a round trip
// proving the token the endpoint issues is one the API accepts, AF-25a, AF-25d and AF-25g (401),
// AF-25b and AF-25f (403), and AF-25c (409). The host under test verifies ID tokens with LocalGoogleIdTokenVerifier —
// see PostgresFixture — so the tokens are locally signed but still genuinely verified. The last region is the scope's
// registration mode (FR-RI-23): a code required (AF-25h, 403), checked and charged (AF-25i, 400), spent with the
// Google User it creates, ignored for one that exists, and of two sign-ups racing one code exactly one account.
[Collection(nameof(FunctionalCollection))]
public class AuthControllerGoogleSignInTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private async Task<GoogleUser> SeedGoogleUserAsync(
        Scope scope, string googleId, string email, bool isDeleted = false, bool emailVerified = true)
    {
        await using var context = db.CreateContext();

        var googleUser = new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = googleId,
            Name = "Existing Signer",
            Email = email,
            EmailVerified = emailVerified,
            ScopeId = scope.Id,
            IsDeleted = isDeleted
        };

        context.GoogleUsers.Add(googleUser);
        await context.SaveChangesAsync();

        return googleUser;
    }

    private Task<HttpOutput<DataOutput<GoogleSignInCommandOutput?>?>> SignInAsync(
        Guid scopeId, string idToken, string? nonce = null) =>
        Gateway.PostAsync<DataOutput<GoogleSignInCommandOutput?>>(
            "/api/auth/google",
            new GoogleSignInCommand { ScopeId = scopeId, IdToken = idToken, Nonce = nonce });

    private async Task<List<GoogleUser>> StoredAsync(Scope scope)
    {
        await using var context = db.CreateContext();

        return await context.GoogleUsers.Where(x => x.ScopeId == scope.Id).ToListAsync();
    }

    /// <summary>Reads the claims out of an issued token, to assert on what UC-25 step 8 requires.</summary>
    private static IdentityUser ClaimsOf(string token) =>
        (IdentityUser)new IdentityUserMapper(TestTokens.Audiences).FromClaims(TokenClaimsReader.Read(token)!)!;

    [FunctionalFact]
    public async Task GivenGoogleSignInEnabledAndUnknownGoogleAccount_WhenPostAuthGoogle_ThenGoogleUserIsCreatedAndTokenReturned()
    {
        // Given a scope with Google sign-in on and a Google account that has never signed in
        // (UC-25 main flow, FR-GO-09)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("newcomer", "gmail.test");

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For(subject, email, name: "New Comer"));

        // Then — response
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Body?.Data?.Token);
        Assert.True(response.Body!.Data!.ExpiresAt > DateTime.UtcNow);
        Assert.Contains(AuthMessages.GoogleSignInSuccessful, response.Body.Messages);

        // Then — database state: one Google User, populated from the token's claims (FR-GO-05) and
        // bound to the scope the sign-in named (FR-GO-06)
        var stored = Assert.Single(await StoredAsync(scope));
        Assert.Equal(subject, stored.GoogleId);
        Assert.Equal(email, stored.Email);
        Assert.Equal("New Comer", stored.Name);
        Assert.True(stored.EmailVerified);
        Assert.Equal("https://lh3.googleusercontent.test/a/photo", stored.ProfilePictureUrl);
        Assert.False(stored.IsDeleted);

        // Then — the token's claims (UC-25 step 8, FR-GO-04)
        var claims = ClaimsOf(response.Body.Data.Token);
        Assert.Equal(stored.PublicId, claims.Id);
        Assert.Equal(stored.Name, claims.DisplayName);
        Assert.Equal((int)Roles.User, claims.RoleId);
        Assert.Equal(scope.PublicId, claims.ScopeId);
        Assert.Empty(claims.OwnedScopeIds);
    }

    [FunctionalFact]
    public async Task GivenExistingGoogleUser_WhenPostAuthGoogle_ThenTokenIsReturnedAndNoDuplicateIsCreated()
    {
        // Given the Google account already signed up in this scope (FR-GO-10)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("returning", "gmail.test");
        var existing = await SeedGoogleUserAsync(scope, subject, email);

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(subject, email));

        // Then — response
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(AuthMessages.GoogleSignInSuccessful, response.Body!.Messages);

        // Then — database state: still one row, and the token names it
        var stored = Assert.Single(await StoredAsync(scope));
        Assert.Equal(existing.PublicId, stored.PublicId);
        Assert.Equal(existing.PublicId, ClaimsOf(response.Body.Data!.Token).Id);
    }

    [FunctionalFact]
    public async Task GivenTokenWithoutProfileClaims_WhenPostAuthGoogle_ThenGoogleUserIsCreatedWithEmptyName()
    {
        // Given a token whose issuer withheld the profile claims — the optional fields stay empty
        // and the account is still created (FR-GO-05)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For(name: null, pictureUrl: null));

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var stored = Assert.Single(await StoredAsync(scope));
        Assert.Equal(string.Empty, stored.Name);
        Assert.Null(stored.ProfilePictureUrl);
        Assert.Equal(stored.Email, ClaimsOf(response.Body!.Data!.Token).DisplayName);
    }

    [FunctionalFact]
    public async Task GivenIssuedToken_WhenCallingAuthenticatedEndpoint_ThenTokenIsAccepted()
    {
        // Given a Google User who has just signed in — the token the endpoint issues must be one the
        // API reads back, as UC-11's suite proves for a password login
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var signIn = await SignInAsync(scope.PublicId, TestGoogleTokens.For());
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);

        // When — a scope read, which a User of the scope is allowed to make
        Authorize(signIn.Body!.Data!.Token);
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput>>($"/api/scopes/{scope.PublicId}");

        // Then — accepted, not 401
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenForgedIdToken_WhenPostAuthGoogle_ThenReturnsUnauthorized()
    {
        // Given a token signed with someone else's key (AF-25a, FR-GO-11)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.SignedWithWrongSecret());

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(AuthMessages.GoogleAuthenticationFailed, response.Body!.Errors);
        Assert.Empty(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenExpiredIdToken_WhenPostAuthGoogle_ThenReturnsUnauthorized()
    {
        // Given a correctly signed token whose lifetime has run out (AF-25a)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For(expiresIn: TimeSpan.FromMinutes(-5)));

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(AuthMessages.GoogleAuthenticationFailed, response.Body!.Errors);
        Assert.Empty(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenMissingIdToken_WhenPostAuthGoogle_ThenReturnsUnauthorized()
    {
        // Given no token at all — UC-25 defines no 400 flow, and needs none: an absent token simply
        // fails verification (AF-25a)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });

        // When
        var response = await SignInAsync(scope.PublicId, string.Empty);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(AuthMessages.GoogleAuthenticationFailed, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenUnknownScope_WhenPostAuthGoogle_ThenReturnsForbidden()
    {
        // Given a scope identifier matching nothing (AF-25b)
        // When
        var response = await SignInAsync(Guid.NewGuid(), TestGoogleTokens.For());

        // Then — 403, not 404: the endpoint is anonymous, so it refuses without saying whether the
        // scope exists
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.GoogleSignInUnavailable, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenLogicallyDeletedScope_WhenPostAuthGoogle_ThenReturnsForbidden()
    {
        // Given the scope is logically deleted (AF-25b, FR-GO-13)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true, IsDeleted = true });

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For());

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.GoogleSignInUnavailable, response.Body!.Errors);
        Assert.Empty(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenGoogleSignInDisabled_WhenPostAuthGoogle_ThenReturnsForbidden()
    {
        // Given an active scope that UC-24 never switched the setting on for (AF-25b, FR-GO-03)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { GoogleSignInEnabled = false });

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For());

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.GoogleSignInUnavailable, response.Body!.Errors);
        Assert.Empty(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenEmailHeldByALogicallyDeletedGoogleUser_WhenPostAuthGoogle_ThenReturnsConflict()
    {
        // Given the address is held in this scope by a Google User that UC-28 logically deleted, and
        // a different Google account now signing up on it.
        //
        // The AF-25c check used to exclude deleted rows while the unique index on
        // (scope_id, lower(email)) does not, so this answered "address is free" and then failed on
        // the insert — a persistence error in place of the 409, for a caller who could never get
        // past it. The check now matches the index.
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("deleted-holder", "gmail.test");
        await SeedGoogleUserAsync(scope, $"google-sub-{Guid.NewGuid():N}", email, isDeleted: true);

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(email: email));

        // Then — a clean 409, and no second row
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(AuthMessages.EmailAlreadyExists, response.Body!.Errors);
        Assert.Single(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenEmailDifferingOnlyByCase_WhenPostAuthGoogle_ThenReturnsConflict()
    {
        // Given the same address in different casing. The application compares with LOWER(), so the
        // index has to as well — over the raw column, "Taken@x" and "taken@x" were two free
        // addresses to the database and one taken address to the handler.
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("cased", "gmail.test");
        await SeedGoogleUserAsync(scope, $"google-sub-{Guid.NewGuid():N}", email.ToUpperInvariant());

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(email: email));

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(AuthMessages.EmailAlreadyExists, response.Body!.Errors);
        Assert.Single(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenEmailAlreadyUsedByAnotherGoogleUserInScope_WhenPostAuthGoogle_ThenReturnsConflict()
    {
        // Given the address is held in this scope by a Google User with a different 'sub'
        // (AF-25c, FR-GO-07)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("taken", "gmail.test");
        await SeedGoogleUserAsync(scope, $"google-sub-{Guid.NewGuid():N}", email);

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(email: email));

        // Then — refused, and no second row was written
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(AuthMessages.EmailAlreadyExists, response.Body!.Errors);
        Assert.Single(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenEmailAlreadyUsedByUserPersonInScope_WhenPostAuthGoogle_ThenReturnsConflict()
    {
        // Given the address belongs to a password-authenticated User of the same scope — the half of
        // FR-GO-07 that spans two tables, so no unique index can enforce it (AF-25c)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("person", "gmail.test");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(email: email));

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(AuthMessages.EmailAlreadyExists, response.Body!.Errors);
        Assert.Empty(await StoredAsync(scope));
    }

    /// <summary>
    ///     Seeds an admin person: no scope membership, which is how UC-06 path b creates one.
    /// </summary>

    [FunctionalFact]
    public async Task GivenEmailAlreadyUsedByAnAdminPerson_WhenPostAuthGoogle_ThenASeparateGoogleUserIsCreated()
    {
        // Threat Model TH-21, established rather than assumed. AF-25c asks whether the address is
        // free "within the scope", and it asks the person half of that question only of persons who
        // hold a SCOPE_USER row. An admin has none — UC-06 path b creates them with no scope
        // association at all — so an admin's address does not read as taken, and the sign-up
        // proceeds.
        //
        // That is not the account takeover it might look like, and this test exists to say which of
        // the two it is. What gets created is a new row in the other identity table, with its own
        // PublicId; the token names that row and claims the User role, which UC-25 issues
        // unconditionally. The admin's person row is untouched and the caller receives none of its
        // authority. What is real is that the address now exists twice across the two tables, which
        // is narrower than FR-GO-07 reads.
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("sysadmin", "gmail.test");
        var admin = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email });

        // When somebody signs in with Google using that same address
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(email: email));

        // Then — it is allowed, and what was created is a Google User, not a claim on the admin
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var created = Assert.Single(await StoredAsync(scope));
        Assert.Equal(email, created.Email);
        Assert.NotEqual(admin.PublicId, created.PublicId);

        // Then — the admin's own record is untouched, and still a System Admin
        await using var context = db.CreateContext();
        var storedAdmin = await context.Persons.AsNoTracking()
            .SingleAsync(person => person.PublicId == admin.PublicId);

        Assert.Equal((long)Roles.SystemAdmin, storedAdmin.RoleId);
        Assert.False(storedAdmin.IsDeleted);
    }

    [FunctionalFact]
    public async Task GivenEmailAlreadyUsedByAnAdminPerson_WhenPostAuthGoogle_ThenTheTokenCarriesOnlyTheUserRole()
    {
        // The half of TH-21 that would matter if it were wrong: the token minted for the colliding
        // address must name the Google User and the User role, never the admin it shares an address
        // with. UC-25 hard-codes Roles.User, and ActorLivenessFilter refuses a Google identity
        // claiming anything else — this pins the outcome from the caller's side.
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("scopeadmin", "gmail.test");
        var admin = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = email });

        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(email: email));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The issued token is spendable, and spends as a User of this scope rather than as an admin:
        // an endpoint the seeded ScopeAdmin could reach is refused to its holder.
        Authorize(response.Body!.Data!.Token);

        var asAdmin = await Gateway.GetAsync<DataOutput<object?>>("/api/scopes");

        Assert.Equal(HttpStatusCode.Forbidden, asAdmin.StatusCode);

        // And the admin's record is still theirs
        await using var context = db.CreateContext();
        Assert.Equal(
            (long)Roles.ScopeAdmin,
            (await context.Persons.AsNoTracking().SingleAsync(p => p.PublicId == admin.PublicId)).RoleId);
    }

    [FunctionalFact]
    public async Task GivenSameEmailInAnotherScope_WhenPostAuthGoogle_ThenGoogleUserIsCreated()
    {
        // Given the address is held in a different scope — FR-GO-07 is per-scope, so it does not
        // collide here
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var otherScope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("shared", "gmail.test");
        await SeedGoogleUserAsync(otherScope, $"google-sub-{Guid.NewGuid():N}", email);

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(email: email));

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(email, Assert.Single(await StoredAsync(scope)).Email);
    }

    [FunctionalFact]
    public async Task GivenLogicallyDeletedGoogleUser_WhenPostAuthGoogle_ThenReturnsUnauthorized()
    {
        // Given the account signed up before and was logically deleted since (AF-25d, FR-GO-12)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("deleted", "gmail.test");
        await SeedGoogleUserAsync(scope, subject, email, isDeleted: true);

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(subject, email));

        // Then — refused with the same message a forged token gets, and the row is neither revived
        // nor duplicated
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(AuthMessages.GoogleAuthenticationFailed, response.Body!.Errors);
        var stored = Assert.Single(await StoredAsync(scope));
        Assert.True(stored.IsDeleted);
    }

    [FunctionalFact]
    public async Task GivenRestrictedGoogleUser_WhenPostAuthGoogle_ThenOnlyASubjectRightsTokenAndTheRowIsLeftAlone()
    {
        // Given an account under a restriction of processing (UC-44): from that moment the identity
        // authenticates for its own rights only (NFR-24, AF-25e), and its record is preserved exactly
        // as it stands
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("restricted", "gmail.test");
        var googleUser = await SeedGoogleUserAsync(scope, subject, email, emailVerified: false);

        // A targeted write, as UC-44's own: the mapping keeps a whole-row save off the restriction (#205)
        await using (var context = db.CreateContext())
        {
            await context.GoogleUsers.Where(x => x.Id == googleUser.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ProcessingRestrictedAt, DateTime.UtcNow));
        }

        // When — with a token that would otherwise refresh the verification flag
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(subject, email));

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body!.Data!.ProcessingRestricted);
        Assert.Contains(AuthMessages.SubjectRightsOnlySignIn, response.Body.Messages);
        var after = Assert.Single(await StoredAsync(scope));
        Assert.False(after.EmailVerified);

        // And the token reaches the subject's rights, and nothing else
        Authorize(response.Body.Data.Token);
        var export = await Gateway.PostAsync<DataOutput<DataExportCommandOutput?>>("/api/auth/data-export", new { });
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var view = await Gateway.GetAsync<DataOutput<object>>(
            $"/api/scopes/{scope.PublicId}/google-users/{googleUser.PublicId}");
        Assert.Equal(HttpStatusCode.Forbidden, view.StatusCode);
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task GivenASignUpTokenWhoseAddressIsNotVerified_WhenPostAuthGoogle_ThenForbiddenAndNothingIsStored(
        bool? emailVerified)
    {
        // Given a first sign-in with email_verified false or absent (AF-25f, FR-GO-07)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For(emailVerified: emailVerified));

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(["Google sign-up requires a verified email address."], response.Body!.Errors);
        Assert.Empty(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenAnUnverifiedSignUpTokenForAnAddressTakenInTheScope_WhenPostAuthGoogle_ThenForbiddenNotConflict()
    {
        // Given the address held by a User person, and a token Google does not vouch for
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("held", "gmail.test");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For(email: email, emailVerified: false));

        // Then — the answer a free address gets: nothing about the scope's addresses
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal([AuthMessages.GoogleEmailNotVerified], response.Body!.Errors);
    }

    // AF-25g (FR-GO-20): an optional nonce binds the token to the client's own sign-in attempt.

    [FunctionalFact]
    public async Task GivenANonceTheTokenCarries_WhenPostAuthGoogle_ThenSignedIn()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var nonce = $"nonce-{Guid.NewGuid():N}";

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(nonce: nonce), nonce);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(await StoredAsync(scope));
    }

    [FunctionalTheory]
    [InlineData("some-other-nonce")]
    [InlineData(null)]
    public async Task GivenANonceTheTokenDoesNotCarry_WhenPostAuthGoogle_ThenUnauthorizedAndNothingIsStored(
        string? tokenNonce)
    {
        // Given a token minted for another nonce, or with none
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For(nonce: tokenNonce), $"nonce-{Guid.NewGuid():N}");

        // Then — answered as any token that fails verification (AF-25a)
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(["Google authentication failed."], response.Body!.Errors);
        Assert.Empty(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenNoNonceInTheRequest_WhenTheTokenCarriesOne_ThenSignedInAsBefore()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(nonce: "unasked"));

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenStoredValueIsVerifiedAndTokenSaysOtherwise_WhenPostAuthGoogle_ThenStoredValueIsDowngraded()
    {
        // Given the refresh running in the direction its unit test can only assert against a mock:
        // a stored true, and a token that actively asserts the address is not verified. FR-GO-19 is
        // "match the token", so this must reach the database — unlike an absent claim, which asserts
        // nothing and leaves the row alone.
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("downgrade", "gmail.test");
        await SeedGoogleUserAsync(scope, subject, email, emailVerified: true);

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For(subject, email, emailVerified: false));

        // Then — the response and the persisted row both report the token's value
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Body!.Data!.EmailVerified);
        var stored = Assert.Single(await StoredAsync(scope));
        Assert.False(stored.EmailVerified);
    }

    [FunctionalFact]
    public async Task GivenStoredValueIsStale_WhenPostAuthGoogle_ThenStoredValueIsRefreshed()
    {
        // Given a Google User registered while their address was unverified, signing in again with
        // a token that now says verified (FR-GO-19)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("stale", "gmail.test");
        await SeedGoogleUserAsync(scope, subject, email, emailVerified: false);

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For(subject, email, emailVerified: true));

        // Then — the response and the persisted row both report the token's value
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body!.Data!.EmailVerified);
        var stored = Assert.Single(await StoredAsync(scope));
        Assert.True(stored.EmailVerified);
    }

    [FunctionalFact]
    public async Task GivenTokenOmitsEmailVerifiedClaim_WhenPostAuthGoogle_ThenStoredVerifiedValueIsKept()
    {
        // Given a verified Google User signing in again with a token that carries no email_verified
        // claim at all — what a client that asked for a token without the email scope presents. An
        // absent claim asserts nothing, so FR-GO-19's refresh must not downgrade the stored value
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("silent-claim", "gmail.test");
        await SeedGoogleUserAsync(scope, subject, email, emailVerified: true);

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For(subject, email, emailVerified: null));

        // Then — the row and the response both still say verified
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body!.Data!.EmailVerified);
        var stored = Assert.Single(await StoredAsync(scope));
        Assert.True(stored.EmailVerified);
    }

    [FunctionalFact]
    public async Task GivenTokenEmailVerifiedClaimIsNull_WhenPostAuthGoogle_ThenStoredVerifiedValueIsKept()
    {
        // Given a verified Google User signing in again with a token whose email_verified claim is
        // present but JSON null. It asserts no more than an omitted claim does, so FR-GO-19's
        // refresh must leave the stored value alone here too rather than read the null as "false"
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("null-claim", "gmail.test");
        await SeedGoogleUserAsync(scope, subject, email, emailVerified: true);

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.WithNullEmailVerified(subject, email));

        // Then — the row and the response both still say verified
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body!.Data!.EmailVerified);
        var stored = Assert.Single(await StoredAsync(scope));
        Assert.True(stored.EmailVerified);
    }

    // Registration mode (FR-RI-23, AF-25h, AF-25i)

    private async Task<(RegistrationInvitation Invitation, IssuedInvitationCode Code)> InviteAsync(
        Scope scope, string email)
    {
        var code = InvitationCode.New();
        await using var context = db.CreateContext();
        var invitation = new RegistrationInvitation
        {
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = email,
            CodeHash = code.Hash,
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return (invitation, code);
    }

    private async Task<RegistrationInvitation> InvitationAsync(RegistrationInvitation invitation)
    {
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AsNoTracking().SingleAsync(x => x.Id == invitation.Id);
    }

    private static void AssertNeitherSpentNorCharged(RegistrationInvitation invitation)
    {
        Assert.Null(invitation.UsedAt);
        Assert.Null(invitation.RegisteredGoogleUserPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    // The anonymous endpoints allow ten requests a minute per caller, and a test host has one. A request names
    // an end user's address under the suite's trusted caller key, so each is counted in a bucket of its own.
    private static void AsEndUser(HttpRequestMessage request)
    {
        request.Headers.Add(AuthRateLimitPartition.CallerKeyHeader, PostgresFixture.TrustedCallerKey);
        request.Headers.Add(
            AuthRateLimitPartition.ClientAddressHeader,
            $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}");
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SignInWithCodeAsync(
        Scope scope, string idToken, string? invitationCode)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/google")
        {
            Content = JsonContent.Create(new { scopeId = scope.PublicId, idToken, invitationCode })
        };
        AsEndUser(request);
        var response = await Gateway.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, document.RootElement.Clone());
    }

    private static List<string> Strings(JsonElement body, string property) =>
        [.. body.GetProperty(property).EnumerateArray().Select(x => x.GetString()!)];

    [FunctionalFact]
    public async Task GivenInviteOnlyAndNoCode_WhenPostAuthGoogle_ThenForbiddenAndTheIdTokenStaysSpent()
    {
        // Given (AF-25h) an invite-only scope, a Google account it has never seen, and an invitation for it
        var scope = await Seeds.ScopeAsync(
            db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("uninvited", "gmail.test");
        var idToken = TestGoogleTokens.For(email: email);
        var (invitation, code) = await InviteAsync(scope, email);

        // When the sign-up forgets the code
        var refused = await SignInWithCodeAsync(scope, idToken, null);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal([AuthMessages.RegistrationByInvitationOnly], Strings(refused.Body, "errors"));
        Assert.Empty(await StoredAsync(scope));

        // And the ID token is spent all the same (FR-GO-21): retrying it with the code is refused as an
        // invalid token, and leaves the invitation for a fresh token
        var retry = await SignInWithCodeAsync(scope, idToken, code.Display);
        Assert.Equal(HttpStatusCode.Unauthorized, retry.Status);
        Assert.Equal([AuthMessages.GoogleAuthenticationFailed], Strings(retry.Body, "errors"));
        Assert.Empty(await StoredAsync(scope));
        AssertNeitherSpentNorCharged(await InvitationAsync(invitation));
    }

    [FunctionalTheory]
    [InlineData(RegistrationModes.InviteOnly)]
    [InlineData(RegistrationModes.OpenWithInvites)]
    public async Task GivenAValidCode_WhenPostAuthGoogle_ThenGoogleUserCreatedCodeSpentAndAudited(RegistrationModes mode)
    {
        // Given (FR-RI-23) an invitation to the Google account's address, in another case
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = mode, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("invited", "gmail.test");
        var (seeded, code) = await InviteAsync(scope, email.ToUpperInvariant());

        // When the code is typed in lower case
        var response = await SignInWithCodeAsync(
            scope, TestGoogleTokens.For(email: email), code.Display.ToLowerInvariant());

        // Then — signed up and in, the response no different from any other sign-in's
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var data = response.Body.GetProperty("data");
        Assert.Equal(
            ["emailVerified", "expiresAt", "processingRestricted", "token"],
            data.EnumerateObject().Select(x => x.Name).Order().ToList());
        var stored = Assert.Single(await StoredAsync(scope));
        Assert.Equal(email, stored.Email);
        Assert.Equal(stored.PublicId, ClaimsOf(data.GetProperty("token").GetString()!).Id);

        // Then — the code is spent for that Google User (FR-RI-10)
        var invitation = await InvitationAsync(seeded);
        Assert.NotNull(invitation.UsedAt);
        Assert.Equal(stored.PublicId, invitation.RegisteredGoogleUserPublicId);
        Assert.Null(invitation.RegisteredPersonPublicId);
        Assert.Equal(0, invitation.FailedAttempts);

        // Then — the anonymous request's audit entry names the Google User it created (NFR-09)
        await using var context = db.CreateContext();
        var entry = await context.AuditLogs.AsNoTracking()
            .SingleAsync(x => x.Action == nameof(GoogleSignInCommand) && x.TargetId == stored.PublicId);
        Assert.True(entry.Succeeded);
        Assert.Null(entry.ActorPersonId);
    }

    [FunctionalFact]
    public async Task GivenACodeForAnotherAddress_WhenPostAuthGoogle_ThenBadRequestAndOneAttemptCharged()
    {
        // Given (FR-RI-11) a code mailed to somebody else
        var scope = await Seeds.ScopeAsync(
            db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly, GoogleSignInEnabled = true });
        var (seeded, code) = await InviteAsync(scope, Seeds.UniqueEmail("somebody-else", "gmail.test"));

        // When
        var response = await SignInWithCodeAsync(
            scope, TestGoogleTokens.For(email: Seeds.UniqueEmail("holder", "gmail.test")), code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(response.Body, "errors"));
        Assert.Empty(await StoredAsync(scope));
        var invitation = await InvitationAsync(seeded);
        Assert.Equal(1, invitation.FailedAttempts);
        Assert.Null(invitation.UsedAt);
    }

    [FunctionalFact]
    public async Task GivenOpenWithoutInvitesAndACode_WhenPostAuthGoogle_ThenBadRequestAndTheCodeIsUntouched()
    {
        // Given (AF-25i) a scope that takes no invitations, and an invitation left over from when it did
        var scope = await Seeds.ScopeAsync(
            db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("leftover", "gmail.test");
        var (seeded, code) = await InviteAsync(scope, email);

        // When
        var response = await SignInWithCodeAsync(scope, TestGoogleTokens.For(email: email), code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(response.Body, "errors"));
        Assert.Empty(await StoredAsync(scope));
        AssertNeitherSpentNorCharged(await InvitationAsync(seeded));
    }

    [FunctionalFact]
    public async Task GivenOpenWithInvitesAndNoCode_WhenPostAuthGoogle_ThenCreatedAndAudited()
    {
        // Given a scope open to anyone that also takes invitations
        var scope = await Seeds.ScopeAsync(
            db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithInvites, GoogleSignInEnabled = true });

        // When
        var response = await SignInWithCodeAsync(scope, TestGoogleTokens.For(email: Seeds.UniqueEmail("open", "gmail.test")), null);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var stored = Assert.Single(await StoredAsync(scope));
        await using var context = db.CreateContext();
        Assert.True(await context.AuditLogs.AnyAsync(
            x => x.Action == nameof(GoogleSignInCommand) && x.TargetId == stored.PublicId && x.Succeeded));
    }

    [FunctionalFact]
    public async Task GivenAnExistingGoogleUserInAnInviteOnlyScope_WhenPostAuthGoogle_ThenSignedInAndAnyCodeIgnored()
    {
        // Given (UC-25 step 7) a Google User who signed up before the scope went invite-only
        var scope = await Seeds.ScopeAsync(
            db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly, GoogleSignInEnabled = true });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("existing", "gmail.test");
        var existing = await SeedGoogleUserAsync(scope, subject, email);
        var (seeded, code) = await InviteAsync(scope, Seeds.UniqueEmail("somebody-else", "gmail.test"));

        // When — once without a code, once with somebody else's
        var withoutCode = await SignInWithCodeAsync(scope, TestGoogleTokens.For(subject, email), null);
        var withCode = await SignInWithCodeAsync(scope, TestGoogleTokens.For(subject, email), code.Display);

        // Then — both sign the account in; the code is neither checked nor charged, nor spent
        Assert.Equal(HttpStatusCode.OK, withoutCode.Status);
        Assert.Equal(HttpStatusCode.OK, withCode.Status);
        Assert.Equal(existing.PublicId, Assert.Single(await StoredAsync(scope)).PublicId);
        AssertNeitherSpentNorCharged(await InvitationAsync(seeded));
    }

    [FunctionalFact]
    public async Task GivenAValidCodeForAnAddressAUserHolds_WhenPostAuthGoogle_ThenConflictAndTheCodeIsNotSpent()
    {
        // Given (AF-25c) an invitation to an address a User person of the scope already holds
        var scope = await Seeds.ScopeAsync(
            db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("held", "gmail.test");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });
        var (seeded, code) = await InviteAsync(scope, email);

        // When
        var response = await SignInWithCodeAsync(scope, TestGoogleTokens.For(email: email), code.Display);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.Status);
        Assert.Equal([AuthMessages.EmailAlreadyExists], Strings(response.Body, "errors"));
        Assert.Empty(await StoredAsync(scope));
        AssertNeitherSpentNorCharged(await InvitationAsync(seeded));
    }

    [FunctionalFact]
    public async Task GivenTwoGoogleAccountsRacingOneCode_WhenBothSignUp_ThenExactlyOneGoogleUserIsCreated()
    {
        // Given (NFR-27, FR-RI-10) one code, and two Google accounts claiming the address it was mailed to
        var scope = await Seeds.ScopeAsync(
            db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly, GoogleSignInEnabled = true });
        var email = Seeds.UniqueEmail("raced", "gmail.test");
        var (seeded, code) = await InviteAsync(scope, email);

        // When
        var results = await Task.WhenAll(
            SignInWithCodeAsync(scope, TestGoogleTokens.For($"google-sub-{Guid.NewGuid():N}", email), code.Display),
            SignInWithCodeAsync(scope, TestGoogleTokens.For($"google-sub-{Guid.NewGuid():N}", email), code.Display));

        // Then — one 200, and the other told its code is spent rather than that the address is taken
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.BadRequest], results.Select(x => x.Status).Order().ToList());
        var loser = results.Single(x => x.Status == HttpStatusCode.BadRequest);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(loser.Body, "errors"));
        var stored = Assert.Single(await StoredAsync(scope));
        var invitation = await InvitationAsync(seeded);
        Assert.Equal(stored.PublicId, invitation.RegisteredGoogleUserPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    // FR-BI-05: a billed scope at its limit takes no new Google User, while those it has keep signing in.

    [FunctionalFact]
    public async Task GivenABilledScopeAtItsLimit_WhenANewGoogleUserSignsIn_Then403()
    {
        // Given
        var (scope, _) = await CustomerSeeds.ScopeAtUserLimitAsync(db, new ScopeOptions
        {
            RegistrationMode = RegistrationModes.OpenWithoutInvites,
            GoogleSignInEnabled = true
        });

        // When
        var response = await SignInAsync(
            scope.PublicId, TestGoogleTokens.For($"google-sub-{Guid.NewGuid():N}", Seeds.UniqueEmail("late", "gmail.test")));

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.ScopeNotAcceptingAccounts, response.Body!.Errors);
        Assert.Empty(await StoredAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenABilledScopeAtItsLimit_WhenAnExistingGoogleUserSignsIn_ThenTheyAreSignedIn()
    {
        // Given — the anti-goal: existing users keep working
        var account = await CustomerSeeds.AccountAsync(db, await CustomerSeeds.PlanAsync(db, maxScopes: 1, maxUsers: 1));
        var scope = await CustomerSeeds.BilledScopeAsync(db, account, new ScopeOptions
        {
            RegistrationMode = RegistrationModes.OpenWithoutInvites,
            GoogleSignInEnabled = true
        });
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("existing", "gmail.test");
        await SeedGoogleUserAsync(scope, subject, email);

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(subject, email));

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // FR-BI-22 (AF-25k): a scope billed to a Suspended account signs nobody in with Google, new or returning.

    private async Task<Scope> SuspendedScopeAsync(RegistrationModes mode = RegistrationModes.OpenWithoutInvites)
    {
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        return await CustomerSeeds.BilledScopeAsync(db, account, new ScopeOptions
        {
            RegistrationMode = mode,
            GoogleSignInEnabled = true
        });
    }

    [FunctionalFact]
    public async Task GivenAGoogleUserInASuspendedScope_WhenSigningIn_Then402AppUnavailable()
    {
        // Given
        var scope = await SuspendedScopeAsync();
        var subject = $"google-sub-{Guid.NewGuid():N}";
        var email = Seeds.UniqueEmail("returning", "gmail.test");
        await SeedGoogleUserAsync(scope, subject, email);

        // When
        var response = await SignInAsync(scope.PublicId, TestGoogleTokens.For(subject, email));

        // Then
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AppUnavailable], response.Body!.Errors);
        Assert.Null(response.Body.Data);
    }

    [FunctionalFact]
    public async Task GivenANewGoogleSignUpInASuspendedScope_WhenSigningIn_Then402AndTheCodeIsNotSpent()
    {
        // Given a valid invitation to the scope
        var scope = await SuspendedScopeAsync(RegistrationModes.InviteOnly);
        var email = Seeds.UniqueEmail("newcomer", "gmail.test");
        var (invitation, code) = await InviteAsync(scope, email);

        // When
        var response = await SignInWithCodeAsync(scope, TestGoogleTokens.For(email: email), code.Display);

        // Then — the end user's answer, not the owner-facing limit; nothing created, nothing spent
        Assert.Equal(HttpStatusCode.PaymentRequired, response.Status);
        Assert.Equal([CustomerAccountMessages.AppUnavailable], Strings(response.Body, "errors"));
        Assert.Empty(await StoredAsync(scope));
        AssertNeitherSpentNorCharged(await InvitationAsync(invitation));
    }
}
