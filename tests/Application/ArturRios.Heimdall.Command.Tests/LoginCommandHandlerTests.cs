using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Hashing;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using FluentValidation;
using FluentValidation.Results;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for LoginCommandHandler (UC-11): the main flow for each of the three roles, AF-11a…
// AF-11e — every one of which must answer with the same InvalidCredentials error and issue no token
// — and AF-11g (a challenge token instead of a full one, for a person with active two-factor
// authentication). AF-11f is covered by LoginCommandValidatorTests; this class checks only that the
// handler stops when validation fails.
public class LoginCommandHandlerTests
{
    private const string Password = "Str0ngPass!";

    private static Scope Scope(long id, bool isDeleted = false) => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        Name = $"scope-{id}",
        IsDeleted = isDeleted
    };

    private static Person Person(long id, string email, Roles role, bool isDeleted = false,
        string password = Password) => new()
        {
            Id = id,
            PublicId = Guid.NewGuid(),
            Name = $"person-{id}",
            Email = email,
            PasswordHash = Hash.EncodeWithRandomSalt(password, out var salt, PasswordHashing.Configuration),
            Salt = salt,
            RoleId = (long)role,
            IsDeleted = isDeleted
        };

    private static Person User(long id, string email, Scope scope, bool isDeleted = false,
        string password = Password)
    {
        var person = Person(id, email, Roles.User, isDeleted, password);
        person.ScopeId = scope.Id;
        person.ScopeMembership = new ScopeUser { ScopeId = scope.Id, Scope = scope };
        return person;
    }

    private static Person ScopeAdmin(long id, string email, params Scope[] owned)
    {
        var person = Person(id, email, Roles.ScopeAdmin);
        person.ScopeOwnerships =
        [
            .. owned
                .Select(scope => new ScopeOwner { ScopeId = scope.Id, Scope = scope })
        ];
        return person;
    }

    private static async Task<AsyncFakeRepository<Person, long>> PersonsWith(params Person[] persons)
    {
        var repository = new AsyncFakeRepository<Person, long>();

        foreach (var person in persons)
        {
            await repository.CreateAsync(person);
        }

        return repository;
    }

    private static Mock<IValidator<LoginCommand>> ValidValidator()
    {
        var validator = new Mock<IValidator<LoginCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<LoginCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());
        return validator;
    }

    /// <summary>
    ///     An issuer that records the subject it was handed, so the tests can assert on the claims
    ///     the token would carry (FR-AU-04) without decoding a JWT — that round trip belongs to
    ///     IdentityUserMapperTests.
    /// </summary>
    private sealed class RecordingIssuer : IAuthTokenIssuer
    {
        public AuthTokenSubject? Subject { get; private set; }

        public (Guid SubjectId, int RoleId)? RightsOnlySubject { get; private set; }

        public Guid? RightsOnlyStamp { get; private set; }

        public Task<AuthToken> IssueAsync(AuthTokenSubject subject)
        {
            Subject = subject;
            return Task.FromResult(
                new AuthToken("issued-token", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        }

        public Task<AuthToken> IssueSubjectRightsOnlyAsync(Guid subjectId, int roleId, Guid? securityStamp)
        {
            RightsOnlySubject = (subjectId, roleId);
            RightsOnlyStamp = securityStamp;
            return Task.FromResult(
                new AuthToken("rights-only-token", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        }
    }

    /// <summary>Records whether AF-11g's challenge token was issued, and for whom, without a real JWT.</summary>
    private sealed class RecordingChallengeTokenIssuer : ITwoFactorChallengeTokenIssuer
    {
        public Guid? PersonId { get; private set; }
        public int? RoleId { get; private set; }
        public Guid? ChallengeId { get; private set; }
        public Guid? SecurityStamp { get; private set; }

        public Task<AuthToken> IssueAsync(Guid personId, int roleId, Guid challengeId, Guid securityStamp)
        {
            PersonId = personId;
            RoleId = roleId;
            ChallengeId = challengeId;
            SecurityStamp = securityStamp;
            return Task.FromResult(
                new AuthToken("challenge-token", new DateTime(2026, 1, 1, 0, 5, 0, DateTimeKind.Utc)));
        }
    }

    private sealed record Fixture(
        AsyncFakeRepository<Person, long> Persons,
        AsyncFakeRepository<TwoFactorAuth, long> TwoFactorAuths,
        AsyncFakeRepository<TwoFactorEmailCode, long> EmailCodes,
        RecordingIssuer TokenIssuer,
        RecordingChallengeTokenIssuer ChallengeTokenIssuer)
    {
        public LoginCommandHandler Handler() =>
            new(
                ValidValidator().Object,
                Persons,
                TwoFactorAuths,
                InMemoryAtomicWrites.Instance,
                // The real issuer over the fake repositories, not a mock of it: these tests assert
                // what lands in EmailCodes — that the prior code was retired and a fresh one written
                // — which is the behaviour the issuer owns. A mock would only prove it was called.
                new TwoFactorEmailCodeIssuer(EmailCodes, EmailCodes, Mock.Of<ITwoFactorEmailSender>(), StubScopeEmailSenders.None,
                InMemoryAtomicWrites.Instance, InMemoryWriteTransactions.Instance),
                ChallengeTokenIssuer,
                new PersonAuthTokenService(TokenIssuer));
    }

    private static Fixture FixtureFor(AsyncFakeRepository<Person, long> persons) =>
        new(persons, new AsyncFakeRepository<TwoFactorAuth, long>(), new AsyncFakeRepository<TwoFactorEmailCode, long>(),
            new RecordingIssuer(), new RecordingChallengeTokenIssuer());

    private static LoginCommandHandler HandlerFor(
        AsyncFakeRepository<Person, long> persons, IAuthTokenIssuer issuer)
    {
        var twoFactorAuths = new AsyncFakeRepository<TwoFactorAuth, long>();
        var emailCodes = new AsyncFakeRepository<TwoFactorEmailCode, long>();

        return new LoginCommandHandler(
            ValidValidator().Object,
            persons,
            twoFactorAuths,
            InMemoryAtomicWrites.Instance,
            new TwoFactorEmailCodeIssuer(emailCodes, emailCodes, Mock.Of<ITwoFactorEmailSender>(), StubScopeEmailSenders.None,
                InMemoryAtomicWrites.Instance, InMemoryWriteTransactions.Instance),
            new RecordingChallengeTokenIssuer(),
            new PersonAuthTokenService(issuer));
    }

    private static LoginCommand Command(string email, string password = Password, Guid? scopeId = null) =>
        new() { Email = email, Password = password, ScopeId = scopeId };

    [UnitFact]
    public async Task GivenUserWithMatchingScopeAndPassword_WhenHandlingLogin_ThenTokenIsIssuedWithScopeClaim()
    {
        // Given a User of a live scope
        var scope = Scope(1);
        var person = User(10, "user@test.local", scope);
        var persons = await PersonsWith(person);
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer)
            .HandleAsync(Command("user@test.local", scopeId: scope.PublicId));

        // Then — output
        Assert.True(output.Success);
        Assert.Equal("issued-token", output.Data!.Token);
        Assert.False(output.Data.RequiresTwoFactor);
        Assert.Contains(AuthMessages.LoginSuccessful, output.Messages);

        // Then — claims: the person's and their scope's PublicIds, no owned scopes
        Assert.Equal(person.PublicId, issuer.Subject!.PersonId);
        Assert.Equal((int)Roles.User, issuer.Subject.RoleId);
        Assert.Equal(scope.PublicId, issuer.Subject.ScopeId);
        Assert.Empty(issuer.Subject.OwnedScopeIds);
    }

    [UnitFact]
    public async Task GivenScopeAdminOwningLiveScopes_WhenHandlingLogin_ThenTokenIsIssuedWithOwnedScopeClaims()
    {
        // Given a ScopeAdmin owning two live scopes, logging in without a scope id
        var first = Scope(1);
        var second = Scope(2);
        var person = ScopeAdmin(10, "admin@test.local", first, second);
        var persons = await PersonsWith(person);
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer).HandleAsync(Command("admin@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.Null(issuer.Subject!.ScopeId);
        Assert.Equal([first.PublicId, second.PublicId], issuer.Subject.OwnedScopeIds);
    }

    [UnitFact]
    public async Task GivenSystemAdmin_WhenHandlingLogin_ThenTokenIsIssuedWithNoScopeClaim()
    {
        // Given a SystemAdmin, who belongs to no scope
        var person = Person(10, "root@test.local", Roles.SystemAdmin);
        var persons = await PersonsWith(person);
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer).HandleAsync(Command("root@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.Equal(person.PublicId, issuer.Subject!.PersonId);
        Assert.Null(issuer.Subject.ScopeId);
        Assert.Empty(issuer.Subject.OwnedScopeIds);
    }

    [UnitFact]
    public async Task GivenEmailInDifferentCase_WhenHandlingLogin_ThenTokenIsIssued()
    {
        // Given the stored email differs only in case from the submitted one
        var person = Person(10, "Admin@Test.Local", Roles.SystemAdmin);
        var persons = await PersonsWith(person);
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer).HandleAsync(Command("admin@test.local"));

        // Then
        Assert.True(output.Success);
    }

    [UnitFact]
    public async Task GivenScopeAdminWithOneLiveAndOneDeletedScope_WhenHandlingLogin_ThenOnlyLiveScopeIsClaimed()
    {
        // Given one owned scope deleted and one still live: FR-AU-07 admits the login, and the token
        // must not claim authority over the scope the system considers gone
        var live = Scope(1);
        var deleted = Scope(2, isDeleted: true);
        var person = ScopeAdmin(10, "admin@test.local", deleted, live);
        var persons = await PersonsWith(person);
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer).HandleAsync(Command("admin@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.Equal([live.PublicId], issuer.Subject!.OwnedScopeIds);
    }

    [UnitFact]
    public async Task GivenTenConsecutiveWrongPasswords_WhenHandlingLogin_ThenTheAccountIsLockedOut()
    {
        // Given an admin whose password an attacker is guessing. The per-IP request limiter bounds
        // how fast one source can try; nothing bounded how many tries the account itself would
        // accept, which is the half a caller spread across many addresses defeats.
        var person = Person(10, "admin@test.local", Roles.SystemAdmin);
        var persons = await PersonsWith(person);
        var issuer = new RecordingIssuer();
        var handler = HandlerFor(persons, issuer);

        // When ten wrong guesses are made
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var wrong = await handler.HandleAsync(Command("admin@test.local", "wrong-password"));

            Assert.False(wrong.Success);
            Assert.Contains(AuthMessages.InvalidCredentials, wrong.Errors);
        }

        // Then the account is locked, and the counter is folded into the lockout rather than left
        // to climb
        var stored = Assert.Single([.. persons.Query()]);
        Assert.NotNull(stored.LockedOutUntil);
        Assert.True(stored.LockedOutUntil > DateTime.UtcNow);
        Assert.Equal(0, stored.FailedLoginAttempts);

        // Then — and the correct password no longer works while the lockout holds, answering with
        // UC-11's ordinary message so the lockout itself is not observable
        var correct = await handler.HandleAsync(Command("admin@test.local"));

        Assert.False(correct.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, correct.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenWrongPasswordsThenTheCorrectOne_WhenHandlingLogin_ThenTheCounterIsCleared()
    {
        // Given a person who mistypes their password a few times and then gets it right. The
        // threshold counts consecutive failures, so a successful login has to reset it — otherwise
        // an account would eventually lock on failures spread over months.
        var person = Person(10, "admin@test.local", Roles.SystemAdmin);
        var persons = await PersonsWith(person);
        var handler = HandlerFor(persons, new RecordingIssuer());

        for (var attempt = 0; attempt < 9; attempt++)
        {
            await handler.HandleAsync(Command("admin@test.local", "wrong-password"));
        }

        Assert.Equal(9, Assert.Single([.. persons.Query()]).FailedLoginAttempts);

        // When
        var output = await handler.HandleAsync(Command("admin@test.local"));

        // Then
        Assert.True(output.Success);

        var stored = Assert.Single([.. persons.Query()]);
        Assert.Equal(0, stored.FailedLoginAttempts);
        Assert.Null(stored.LockedOutUntil);
    }

    [UnitFact]
    public async Task GivenAnExpiredLockout_WhenHandlingLogin_ThenTheCorrectPasswordWorksAgain()
    {
        // Given a lockout that has run its course. It is a window, not a latch an administrator has
        // to clear: reaching the threshold needs nothing but wrong guesses, so a permanent lock
        // would hand any anonymous caller a denial of service against any address they know.
        var person = Person(10, "admin@test.local", Roles.SystemAdmin);
        person.LockedOutUntil = DateTime.UtcNow.AddMinutes(-1);
        var persons = await PersonsWith(person);
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer).HandleAsync(Command("admin@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.NotNull(issuer.Subject);
        Assert.Null(Assert.Single([.. persons.Query()]).LockedOutUntil);
    }

    [UnitFact]
    public async Task GivenUnknownEmail_WhenHandlingLogin_ThenReturnsInvalidCredentials()
    {
        // Given — AF-11a
        var persons = await PersonsWith(Person(10, "admin@test.local", Roles.SystemAdmin));
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer).HandleAsync(Command("nobody@test.local"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenUserOfAnotherScope_WhenHandlingLogin_ThenReturnsInvalidCredentials()
    {
        // Given — AF-11a: the email exists, but as a User of a different scope. Two Users may share
        // an email across scopes, so the scope is part of the identity.
        var theirScope = Scope(1);
        var otherScope = Scope(2);
        var persons = await PersonsWith(User(10, "user@test.local", theirScope));
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer)
            .HandleAsync(Command("user@test.local", scopeId: otherScope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenUserEmailWithoutScopeId_WhenHandlingLogin_ThenReturnsInvalidCredentials()
    {
        // Given — AF-11a: without a scope id the lookup is the admin one, which must not reach a User
        var scope = Scope(1);
        var persons = await PersonsWith(User(10, "user@test.local", scope));
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer).HandleAsync(Command("user@test.local"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenWrongPassword_WhenHandlingLogin_ThenReturnsInvalidCredentials()
    {
        // Given — AF-11b
        var persons = await PersonsWith(Person(10, "admin@test.local", Roles.SystemAdmin));
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer)
            .HandleAsync(Command("admin@test.local", password: "Wr0ngPass!"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenLogicallyDeletedPerson_WhenHandlingLogin_ThenReturnsInvalidCredentials()
    {
        // Given — AF-11c (FR-AU-05): correct credentials, deleted account
        var persons = await PersonsWith(
            Person(10, "admin@test.local", Roles.SystemAdmin, isDeleted: true));
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer).HandleAsync(Command("admin@test.local"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenUserWhoseScopeIsDeleted_WhenHandlingLogin_ThenReturnsInvalidCredentials()
    {
        // Given — AF-11d (FR-AU-06)
        var scope = Scope(1, isDeleted: true);
        var persons = await PersonsWith(User(10, "user@test.local", scope));
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer)
            .HandleAsync(Command("user@test.local", scopeId: scope.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenScopeAdminWhoseScopesAreAllDeleted_WhenHandlingLogin_ThenReturnsInvalidCredentials()
    {
        // Given — AF-11e (FR-AU-07)
        var persons = await PersonsWith(ScopeAdmin(
            10, "admin@test.local", Scope(1, isDeleted: true), Scope(2, isDeleted: true)));
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(persons, issuer).HandleAsync(Command("admin@test.local"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenInvalidInput_WhenHandlingLogin_ThenReturnsValidationErrorAndIssuesNoToken()
    {
        // Given — AF-11f: the validator rejects the command, so no lookup should happen
        var persons = await PersonsWith(Person(10, "admin@test.local", Roles.SystemAdmin));
        var issuer = new RecordingIssuer();
        var validator = new Mock<IValidator<LoginCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<LoginCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult([
                new ValidationFailure(nameof(LoginCommand.Email), AuthMessages.EmailRequired)
            ]));
        var twoFactorAuths = new AsyncFakeRepository<TwoFactorAuth, long>();
        var emailCodes = new AsyncFakeRepository<TwoFactorEmailCode, long>();
        var handler = new LoginCommandHandler(
            validator.Object,
            persons,
            twoFactorAuths,
            InMemoryAtomicWrites.Instance,
            new TwoFactorEmailCodeIssuer(emailCodes, emailCodes, Mock.Of<ITwoFactorEmailSender>(), StubScopeEmailSenders.None,
                InMemoryAtomicWrites.Instance, InMemoryWriteTransactions.Instance),
            new RecordingChallengeTokenIssuer(),
            new PersonAuthTokenService(issuer));

        // When
        var output = await handler.HandleAsync(Command("admin@test.local"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.EmailRequired, output.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenPersonWithActiveTwoFactorAuth_WhenHandlingLogin_ThenChallengeTokenIsIssuedInsteadOfFullToken()
    {
        // Given — AF-11g (FR-2F-07): correct credentials, but active 2FA
        var person = Person(10, "admin@test.local", Roles.SystemAdmin);
        person.EmailVerified = true;
        var fixture = FixtureFor(await PersonsWith(person));
        await fixture.TwoFactorAuths.CreateAsync(new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = true,
            AppEnabled = true,
            EmailEnabled = true
        });

        // When
        var output = await fixture.Handler().HandleAsync(Command("admin@test.local"));

        // Then — a challenge token, not a full one
        Assert.True(output.Success);
        Assert.True(output.Data!.RequiresTwoFactor);
        Assert.Equal("challenge-token", output.Data.ChallengeToken);
        Assert.Null(output.Data.Token);
        Assert.Null(output.Data.ExpiresAt);
        // The caller has passed only the first factor, so the challenge response says nothing about
        // the account — they get this from /api/auth/2fa/verify instead (UC-38).
        Assert.Null(output.Data.EmailVerified);
        Assert.Equal(["App", "Email"], output.Data.AvailableMethods);
        Assert.Contains(AuthMessages.TwoFactorRequired, output.Messages);

        // Then — no full token was ever built, and the challenge named the right person
        Assert.Null(fixture.TokenIssuer.Subject);
        Assert.Equal(person.PublicId, fixture.ChallengeTokenIssuer.PersonId);

        // Then — FR-2F-10: the challenge the token names is the configuration's outstanding one
        var configuration = fixture.TwoFactorAuths.Query().Single(x => x.PersonId == person.Id);
        Assert.NotNull(configuration.ChallengeId);
        Assert.Equal(configuration.ChallengeId, fixture.ChallengeTokenIssuer.ChallengeId);
        Assert.Equal((int)Roles.SystemAdmin, fixture.ChallengeTokenIssuer.RoleId);
    }

    [UnitFact]
    public async Task GivenPersonWithOnlyAppTwoFactorEnabled_WhenHandlingLogin_ThenAvailableMethodsListsAppOnly()
    {
        // Given — AF-11g, App method only
        var person = Person(10, "app-only@test.local", Roles.SystemAdmin);
        var fixture = FixtureFor(await PersonsWith(person));
        await fixture.TwoFactorAuths.CreateAsync(new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = true,
            AppEnabled = true,
            EmailEnabled = false
        });

        // When
        var output = await fixture.Handler().HandleAsync(Command("app-only@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.Equal(["App"], output.Data!.AvailableMethods);
        Assert.Empty(fixture.EmailCodes.Query().ToList());
    }

    [UnitFact]
    public async Task GivenPersonWithEmailTwoFactorEnabled_WhenHandlingLogin_ThenFreshEmailCodeIsIssued()
    {
        // Given — AF-11g/FR-2F-08: the Email method is enabled, so a fresh code must be mailed
        var person = Person(10, "email-2fa@test.local", Roles.SystemAdmin);
        var fixture = FixtureFor(await PersonsWith(person));
        var twoFactorAuth = new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = true,
            AppEnabled = false,
            EmailEnabled = true
        };
        await fixture.TwoFactorAuths.CreateAsync(twoFactorAuth);
        var stale = new TwoFactorEmailCode
        {
            TwoFactorAuthId = twoFactorAuth.Id,
            CodeHash = [9, 9, 9],
            Salt = [1, 1, 1],
            ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            Used = false
        };
        await fixture.EmailCodes.CreateAsync(stale);

        // When
        var output = await fixture.Handler().HandleAsync(Command("email-2fa@test.local"));

        // Then — the prior outstanding code was retired and a fresh one issued
        Assert.True(output.Success);
        Assert.True(stale.Used);
        Assert.Equal(2, fixture.EmailCodes.Query().ToList().Count);
        Assert.Single([.. fixture.EmailCodes.Query()], code => !code.Used);
    }

    [UnitFact]
    public async Task GivenPersonWithNoTwoFactorAuthRow_WhenHandlingLogin_ThenFullTokenIsIssuedAsBefore()
    {
        // Given — regression: a person with no TwoFactorAuth row at all must log in exactly as before
        // UC-38 existed.
        var person = Person(10, "no-2fa@test.local", Roles.SystemAdmin);
        var fixture = FixtureFor(await PersonsWith(person));

        // When
        var output = await fixture.Handler().HandleAsync(Command("no-2fa@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.False(output.Data!.RequiresTwoFactor);
        Assert.Equal("issued-token", output.Data.Token);
        Assert.Null(output.Data.ChallengeToken);
        Assert.Null(output.Data.AvailableMethods);
        Assert.Contains(AuthMessages.LoginSuccessful, output.Messages);
        Assert.Null(fixture.ChallengeTokenIssuer.PersonId);
    }

    [UnitFact]
    public async Task GivenPersonWithInactiveTwoFactorAuthRow_WhenHandlingLogin_ThenFullTokenIsIssued()
    {
        // Given — a pending (never confirmed) UC-36/UC-37 setup must not gate login: only
        // IsActive == true does (FR-2F-07)
        var person = Person(10, "pending-2fa@test.local", Roles.SystemAdmin);
        var fixture = FixtureFor(await PersonsWith(person));
        await fixture.TwoFactorAuths.CreateAsync(new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = false,
            AppEnabled = true
        });

        // When
        var output = await fixture.Handler().HandleAsync(Command("pending-2fa@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.False(output.Data!.RequiresTwoFactor);
        Assert.Equal("issued-token", output.Data.Token);
    }

    [UnitFact]
    public async Task GivenVerifiedPerson_WhenHandlingLogin_ThenOutputReportsEmailVerifiedTrue()
    {
        // Given a person whose address has been verified (FR-EV-05)
        var person = Person(10, "verified@test.local", Roles.SystemAdmin);
        person.EmailVerified = true;
        var handler = FixtureFor(await PersonsWith(person)).Handler();

        // When
        var output = await handler.HandleAsync(Command("verified@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.EmailVerified);
    }

    [UnitFact]
    public async Task GivenUnverifiedPerson_WhenHandlingLogin_ThenOutputReportsEmailVerifiedFalse()
    {
        // Given a person who has not yet clicked their verification link — the case the field
        // exists for, since the client must know to prompt them (UC-15)
        var person = Person(10, "unverified@test.local", Roles.SystemAdmin);
        person.EmailVerified = false;
        var handler = FixtureFor(await PersonsWith(person)).Handler();

        // When
        var output = await handler.HandleAsync(Command("unverified@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.False(output.Data!.EmailVerified);
    }

    [UnitFact]
    public async Task GivenRestrictedPerson_WhenHandlingLogin_ThenOnlyASubjectRightsTokenIsIssued()
    {
        // Given — NFR-24: processing of this User's identity is restricted
        var scope = Scope(1);
        var person = User(10, "restricted@test.local", scope);
        person.ProcessingRestrictedAt = DateTime.UtcNow.AddDays(-1);
        person.EmailVerified = true;
        var fixture = FixtureFor(await PersonsWith(person));

        // When
        var output = await fixture.Handler().HandleAsync(Command("restricted@test.local", scopeId: scope.PublicId));

        // Then — a subject-rights-only token for the person and their role, never a full one
        Assert.True(output.Success);
        Assert.Equal("rights-only-token", output.Data!.Token);
        Assert.True(output.Data.ProcessingRestricted);
        Assert.False(output.Data.RequiresTwoFactor);
        Assert.True(output.Data.EmailVerified);
        Assert.Contains(AuthMessages.SubjectRightsOnlySignIn, output.Messages);
        Assert.Null(fixture.TokenIssuer.Subject);
        Assert.Equal((person.PublicId, (int)Roles.User), fixture.TokenIssuer.RightsOnlySubject);
    }

    [UnitFact]
    public async Task GivenRestrictedPersonWithAWrongPassword_WhenHandlingLogin_ThenReturnsInvalidCredentials()
    {
        // Given — the restriction is disclosed only to the holder of the password
        var person = Person(10, "restricted@test.local", Roles.SystemAdmin);
        person.ProcessingRestrictedAt = DateTime.UtcNow;
        var fixture = FixtureFor(await PersonsWith(person));

        // When
        var output = await fixture.Handler().HandleAsync(Command("restricted@test.local", password: "Wr0ngPass!"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(fixture.TokenIssuer.RightsOnlySubject);
    }

    [UnitFact]
    public async Task GivenRestrictedAndSuspendedPerson_WhenHandlingLogin_ThenOnlyASubjectRightsTokenIsIssued()
    {
        // Given — a suspended subject keeps their rights until anonymised (UC-41, UC-44), and their
        // scope's deletion does not matter to a token that claims no scope
        var scope = Scope(1, isDeleted: true);
        var person = User(10, "restricted@test.local", scope, isDeleted: true);
        person.ProcessingRestrictedAt = DateTime.UtcNow;
        var fixture = FixtureFor(await PersonsWith(person));

        // When
        var output = await fixture.Handler().HandleAsync(Command("restricted@test.local", scopeId: scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.ProcessingRestricted);
        Assert.Equal(person.PublicId, fixture.TokenIssuer.RightsOnlySubject!.Value.SubjectId);
        Assert.Null(fixture.TokenIssuer.Subject);
    }

    [UnitFact]
    public async Task GivenRestrictedPersonWithActiveTwoFactorAuth_WhenHandlingLogin_ThenAChallengeIsIssuedFirst()
    {
        // Given — the second factor guards the rights the token would admit
        var person = Person(10, "restricted@test.local", Roles.SystemAdmin);
        person.ProcessingRestrictedAt = DateTime.UtcNow;
        var fixture = FixtureFor(await PersonsWith(person));
        await fixture.TwoFactorAuths.CreateAsync(new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = true,
            AppEnabled = false,
            EmailEnabled = true
        });

        // When
        var output = await fixture.Handler().HandleAsync(Command("restricted@test.local"));

        // Then — a challenge, and the email code the subject asked for
        Assert.True(output.Success);
        Assert.True(output.Data!.RequiresTwoFactor);
        Assert.False(output.Data.ProcessingRestricted);
        Assert.Null(output.Data.Token);
        Assert.Null(fixture.TokenIssuer.RightsOnlySubject);
        Assert.Equal(person.PublicId, fixture.ChallengeTokenIssuer.PersonId);
        Assert.Single([.. fixture.EmailCodes.Query()]);
    }

    [UnitFact]
    public async Task GivenAnonymisedPerson_WhenHandlingLogin_ThenReturnsInvalidCredentials()
    {
        // Given — NFR-20: nobody's any more, restricted or not
        var person = Person(10, "gone@test.local", Roles.SystemAdmin, isDeleted: true);
        person.AnonymisedAt = DateTime.UtcNow;
        person.ProcessingRestrictedAt = DateTime.UtcNow;
        var fixture = FixtureFor(await PersonsWith(person));

        // When
        var output = await fixture.Handler().HandleAsync(Command("gone@test.local"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(fixture.TokenIssuer.RightsOnlySubject);
        Assert.Null(fixture.TokenIssuer.Subject);
    }

    // FR-AU-11: every person token UC-11 issues carries the person's current security stamp.

    [UnitFact]
    public async Task GivenSystemAdmin_WhenHandlingLogin_ThenTheTokenCarriesTheirSecurityStamp()
    {
        // Given
        var person = Person(10, "root@test.local", Roles.SystemAdmin);
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(await PersonsWith(person), issuer).HandleAsync(Command("root@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.Equal(person.SecurityStamp, issuer.Subject!.SecurityStamp);
    }

    [UnitFact]
    public async Task GivenPersonWithActiveTwoFactorAuth_WhenHandlingLogin_ThenTheChallengeCarriesTheirSecurityStamp()
    {
        // Given
        var person = Person(10, "admin@test.local", Roles.SystemAdmin);
        var fixture = FixtureFor(await PersonsWith(person));
        await fixture.TwoFactorAuths.CreateAsync(new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = true,
            AppEnabled = true
        });

        // When
        var output = await fixture.Handler().HandleAsync(Command("admin@test.local"));

        // Then
        Assert.True(output.Data!.RequiresTwoFactor);
        Assert.Equal(person.SecurityStamp, fixture.ChallengeTokenIssuer.SecurityStamp);
    }

    [UnitFact]
    public async Task GivenRestrictedPerson_WhenHandlingLogin_ThenTheSubjectRightsTokenCarriesTheirSecurityStamp()
    {
        // Given
        var person = Person(10, "restricted-admin@test.local", Roles.SystemAdmin);
        person.ProcessingRestrictedAt = DateTime.UtcNow.AddDays(-1);
        var fixture = FixtureFor(await PersonsWith(person));

        // When
        var output = await fixture.Handler().HandleAsync(Command("restricted-admin@test.local"));

        // Then
        Assert.True(output.Data!.ProcessingRestricted);
        Assert.Equal(person.SecurityStamp, fixture.TokenIssuer.RightsOnlyStamp);
    }

    // AF-11e's exception (FR-BI-03): a customer signs in before their first scope exists.

    [UnitFact]
    public async Task GivenAScopeAdminWithACustomerAccountAndNoScope_WhenSigningIn_ThenATokenIsIssued()
    {
        // Given
        var holder = ScopeAdmin(10, "customer@test.local");
        holder.CustomerAccount = new CustomerAccount { PersonId = holder.Id };
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(await PersonsWith(holder), issuer).HandleAsync(Command("customer@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.True(issuer.Subject!.HoldsCustomerAccount);
        Assert.Empty(issuer.Subject.OwnedScopeIds);
    }

    [UnitFact]
    public async Task GivenAScopeAdminWithoutAccountOrScope_WhenSigningIn_ThenInvalidCredentials()
    {
        // Given
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(await PersonsWith(ScopeAdmin(10, "nobody@test.local")), issuer)
            .HandleAsync(Command("nobody@test.local"));

        // Then
        Assert.Contains(AuthMessages.InvalidCredentials, output.Errors);
        Assert.Null(issuer.Subject);
    }

    [UnitFact]
    public async Task GivenAScopeAdminWithALiveScopeAndNoAccount_WhenSigningIn_ThenTheSubjectHoldsNoAccount()
    {
        // Given
        var issuer = new RecordingIssuer();

        // When
        var output = await HandlerFor(await PersonsWith(ScopeAdmin(10, "admin@test.local", Scope(1))), issuer)
            .HandleAsync(Command("admin@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.False(issuer.Subject!.HoldsCustomerAccount);
    }

    // FR-BI-22 (AF-11e, AF-11j): a scope billed to a Suspended account.

    private static Scope BilledScope(long id, CustomerAccountStatuses status)
    {
        var account = new CustomerAccount { Id = id, PersonId = 999, Status = status };
        return new Scope
        {
            Id = id,
            PublicId = Guid.NewGuid(),
            Name = $"scope-{id}",
            CustomerAccountId = account.Id,
            CustomerAccount = account
        };
    }

    [UnitFact]
    public async Task GivenAUserInASuspendedScope_WhenSigningIn_Then402AppUnavailable()
    {
        // Given
        var scope = BilledScope(1, CustomerAccountStatuses.Suspended);
        var fixture = FixtureFor(await PersonsWith(User(10, "user@test.local", scope)));

        // When
        var output = await fixture.Handler().HandleAsync(Command("user@test.local", scopeId: scope.PublicId));

        // Then — no token, and the answer says nothing of billing
        Assert.Equal([CustomerAccountMessages.AppUnavailable], output.Errors);
        Assert.Null(output.Data);
        Assert.Null(fixture.TokenIssuer.Subject);
    }

    [UnitFact]
    public async Task GivenAUserInASuspendedScope_WhenTheWrongPasswordIsGiven_ThenTheUsual401()
    {
        // Given
        var scope = BilledScope(1, CustomerAccountStatuses.Suspended);
        var person = User(10, "user@test.local", scope);
        var fixture = FixtureFor(await PersonsWith(person));

        // When
        var output = await fixture.Handler()
            .HandleAsync(Command("user@test.local", password: "Wr0ngPass!", scopeId: scope.PublicId));

        // Then — AF-11b as before, the attempt counted
        Assert.Equal([AuthMessages.InvalidCredentials], output.Errors);
        Assert.Equal(1, fixture.Persons.Query().Single(x => x.Id == person.Id).FailedLoginAttempts);
    }

    [UnitFact]
    public async Task GivenAUserInASuspendedScopeWithTwoFactor_WhenSigningIn_ThenTheChallengeIsIssuedAsToday()
    {
        // Given — the decision waits for the second factor (UC-38's AF-38e)
        var scope = BilledScope(1, CustomerAccountStatuses.Suspended);
        var person = User(10, "user@test.local", scope);
        var fixture = FixtureFor(await PersonsWith(person));
        await fixture.TwoFactorAuths.CreateAsync(new TwoFactorAuth { PersonId = person.Id, IsActive = true, AppEnabled = true });

        // When
        var output = await fixture.Handler().HandleAsync(Command("user@test.local", scopeId: scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.RequiresTwoFactor);
        Assert.Null(fixture.TokenIssuer.Subject);
    }

    [UnitFact]
    public async Task GivenTheHolder_WhenSigningIn_ThenTheSuspendedScopesAreClaimed()
    {
        // Given
        var suspended = BilledScope(1, CustomerAccountStatuses.Suspended);
        var holder = ScopeAdmin(10, "holder@test.local", suspended);
        holder.CustomerAccount = suspended.CustomerAccount;
        var fixture = FixtureFor(await PersonsWith(holder));
        // The fake store assigns the id, so the account names its holder once it is known.
        suspended.CustomerAccount!.PersonId = holder.Id;

        // When
        var output = await fixture.Handler().HandleAsync(Command("holder@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.Equal([suspended.PublicId], fixture.TokenIssuer.Subject!.OwnedScopeIds);
        Assert.True(fixture.TokenIssuer.Subject.HoldsCustomerAccount);
    }

    [UnitFact]
    public async Task GivenACoOwnerWithAnotherScope_WhenSigningIn_ThenOnlyTheOtherScopeIsClaimed()
    {
        // Given
        var suspended = BilledScope(1, CustomerAccountStatuses.Suspended);
        var other = Scope(2);
        var fixture = FixtureFor(await PersonsWith(ScopeAdmin(10, "coowner@test.local", suspended, other)));

        // When
        var output = await fixture.Handler().HandleAsync(Command("coowner@test.local"));

        // Then
        Assert.True(output.Success);
        Assert.Equal([other.PublicId], fixture.TokenIssuer.Subject!.OwnedScopeIds);
    }

    [UnitFact]
    public async Task GivenACoOwnerWithOnlySuspendedScopes_WhenSigningIn_ThenAF11e()
    {
        // Given
        var fixture = FixtureFor(await PersonsWith(
            ScopeAdmin(10, "coowner@test.local", BilledScope(1, CustomerAccountStatuses.Suspended))));

        // When
        var output = await fixture.Handler().HandleAsync(Command("coowner@test.local"));

        // Then — the uniform 401
        Assert.Equal([AuthMessages.InvalidCredentials], output.Errors);
        Assert.Null(fixture.TokenIssuer.Subject);
    }

    [UnitFact]
    public async Task GivenAPastDueAccount_WhenItsUsersSignIn_ThenTheyAreServed()
    {
        // Given
        var scope = BilledScope(1, CustomerAccountStatuses.PastDue);
        var fixture = FixtureFor(await PersonsWith(
            User(10, "user@test.local", scope), ScopeAdmin(11, "coowner@test.local", scope)));

        // When
        var user = await fixture.Handler().HandleAsync(Command("user@test.local", scopeId: scope.PublicId));
        var coOwner = await fixture.Handler().HandleAsync(Command("coowner@test.local"));

        // Then
        Assert.True(user.Success);
        Assert.True(coOwner.Success);
        Assert.Equal([scope.PublicId], fixture.TokenIssuer.Subject!.OwnedScopeIds);
    }
}
