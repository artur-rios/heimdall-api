using System.Linq.Expressions;
using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Handlers;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Retention;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using ArturRios.Util.WebApi.Security.Authentication;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/auth/login (UC-11, FR-AU-01…07): the main flow for each of the
// three roles with assertions on the issued token's claims, a round trip proving the token the
// endpoint issues is one the API accepts, AF-11a…AF-11e (401), and AF-11f (400).
[Collection(nameof(FunctionalCollection))]
public class AuthControllerLoginTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Password = Seeds.Password;

    private Task<HttpOutput<DataOutput<LoginCommandOutput?>?>> LoginAsync(
        string email, string password = Password, Guid? scopeId = null) =>
        Gateway.PostAsync<DataOutput<LoginCommandOutput?>>(
            "/api/auth/login",
            new LoginCommand { Email = email, Password = password, ScopeId = scopeId });

    /// <summary>Reads the claims out of an issued token, to assert on what FR-AU-04 requires.</summary>
    private static IdentityUser ClaimsOf(string token) =>
        (IdentityUser)new IdentityUserMapper(TestTokens.Audiences).FromClaims(TokenClaimsReader.Read(token)!)!;

    [FunctionalFact]
    public async Task GivenUserWithScopeIdAndCorrectPassword_WhenPostLogin_ThenTokenCarriesPersonAndScope()
    {
        // Given a User of a live scope
        var scope = await Seeds.ScopeAsync(db);
        var email = Seeds.UniqueEmail("user");
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        // When
        var response = await LoginAsync(email, scopeId: scope.PublicId);

        // Then — response
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Body?.Data?.Token);
        Assert.True(response.Body!.Data!.ExpiresAt > DateTime.UtcNow);
        Assert.Contains(AuthMessages.LoginSuccessful, response.Body.Messages);

        // Then — the token's claims (FR-AU-04)
        var claims = ClaimsOf(response.Body.Data.Token!);
        Assert.Equal(person.PublicId, claims.Id);
        Assert.Equal(person.Name, claims.DisplayName);
        Assert.Equal((int)Roles.User, claims.RoleId);
        Assert.Equal(scope.PublicId, claims.ScopeId);
        Assert.Empty(claims.OwnedScopeIds);
    }

    [FunctionalFact]
    public async Task GivenScopeAdminWithoutScopeId_WhenPostLogin_ThenTokenCarriesOwnedScopes()
    {
        // Given a ScopeAdmin owning two live scopes
        var first = await Seeds.ScopeAsync(db);
        var second = await Seeds.ScopeAsync(db);
        var email = Seeds.UniqueEmail("admin");
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = email, Owns = [first, second] });

        // When
        var response = await LoginAsync(email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var claims = ClaimsOf(response.Body!.Data!.Token!);
        Assert.Equal(person.PublicId, claims.Id);
        Assert.Null(claims.ScopeId);
        Assert.Equal(new[] { first.PublicId, second.PublicId }.Order(), claims.OwnedScopeIds.Order());
    }

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenPostLogin_ThenTokenCarriesNoScopeClaim()
    {
        // Given the master System Admin the API seeds on start-up
        // When
        var response = await LoginAsync(PostgresFixture.MasterUserEmail, PostgresFixture.MasterUserPassword);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var claims = ClaimsOf(response.Body!.Data!.Token!);
        Assert.Equal((int)Roles.SystemAdmin, claims.RoleId);
        Assert.Null(claims.ScopeId);
        Assert.Empty(claims.OwnedScopeIds);
    }

    [FunctionalFact]
    public async Task GivenIssuedToken_WhenCallingAuthenticatedEndpoint_ThenRequestIsAuthorized()
    {
        // Given a token obtained by actually logging in — the round trip that proves the claims this
        // API writes are the claims it reads back
        var login = await LoginAsync(PostgresFixture.MasterUserEmail, PostgresFixture.MasterUserPassword);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = Seeds.UniqueEmail("member"), MemberOf = scope });
        Authorize(login.Body!.Data!.Token!);

        // When the token is used on an endpoint that requires authentication
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{person.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(person.PublicId, response.Body?.Data?.Id);
    }

    [FunctionalFact]
    public async Task GivenEmailDifferingInCase_WhenPostLogin_ThenLoginSucceeds()
    {
        // Given a stored email in mixed case
        var email = Seeds.UniqueEmail("MiXeD").ToUpperInvariant();
        await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email });

        // When authenticating with the lower-case form
        var response = await LoginAsync(email.ToLowerInvariant());

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenUnknownEmail_WhenPostLogin_ThenUnauthorized()
    {
        // Given — AF-11a
        // When
        var response = await LoginAsync(Seeds.UniqueEmail("nobody"));

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(AuthMessages.InvalidCredentials, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenUserAndWrongScopeId_WhenPostLogin_ThenUnauthorized()
    {
        // Given — AF-11a: the User exists, but in another scope
        var theirScope = await Seeds.ScopeAsync(db);
        var otherScope = await Seeds.ScopeAsync(db);
        var email = Seeds.UniqueEmail("user");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = theirScope });

        // When
        var response = await LoginAsync(email, scopeId: otherScope.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenUserEmailWithoutScopeId_WhenPostLogin_ThenUnauthorized()
    {
        // Given — AF-11a: without a scope id the admin lookup runs, which must not reach a User
        var scope = await Seeds.ScopeAsync(db);
        var email = Seeds.UniqueEmail("user");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        // When
        var response = await LoginAsync(email);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenWrongPassword_WhenPostLogin_ThenUnauthorized()
    {
        // Given — AF-11b
        var email = Seeds.UniqueEmail("admin");
        await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email });

        // When
        var response = await LoginAsync(email, password: "Wr0ng-Pass!");

        // Then — the same answer as an unknown email, so the two cannot be told apart
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(AuthMessages.InvalidCredentials, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenLogicallyDeletedPerson_WhenPostLogin_ThenUnauthorized()
    {
        // Given — AF-11c (FR-AU-05): correct credentials, deleted account
        var email = Seeds.UniqueEmail("deleted");
        await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email, IsDeleted = true });

        // When
        var response = await LoginAsync(email);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenUserWhoseScopeIsDeleted_WhenPostLogin_ThenUnauthorized()
    {
        // Given — AF-11d (FR-AU-06)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { IsDeleted = true });
        var email = Seeds.UniqueEmail("user");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        // When
        var response = await LoginAsync(email, scopeId: scope.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenScopeAdminWhoseScopesAreAllDeleted_WhenPostLogin_ThenUnauthorized()
    {
        // Given — AF-11e (FR-AU-07)
        var first = await Seeds.ScopeAsync(db, new ScopeOptions { IsDeleted = true });
        var second = await Seeds.ScopeAsync(db, new ScopeOptions { IsDeleted = true });
        var email = Seeds.UniqueEmail("admin");
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = email, Owns = [first, second] });

        // When
        var response = await LoginAsync(email);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenScopeAdminWithOneLiveScope_WhenPostLogin_ThenOnlyLiveScopeIsClaimed()
    {
        // Given — the AF-11e boundary: one owned scope deleted, one live
        var live = await Seeds.ScopeAsync(db);
        var deleted = await Seeds.ScopeAsync(db, new ScopeOptions { IsDeleted = true });
        var email = Seeds.UniqueEmail("admin");
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = email, Owns = [deleted, live] });

        // When
        var response = await LoginAsync(email);

        // Then the login is admitted and the token claims only the surviving scope
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([live.PublicId], ClaimsOf(response.Body!.Data!.Token!).OwnedScopeIds);
    }

    [FunctionalTheory]
    [InlineData("", Password)]
    [InlineData("not-an-email", Password)]
    [InlineData("someone@test.local", "")]
    public async Task GivenMalformedCredentials_WhenPostLogin_ThenBadRequest(string email, string password)
    {
        // Given — AF-11f
        // When
        var response = await LoginAsync(email, password);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoBearerToken_WhenPostLogin_ThenEndpointAnswersAnonymously()
    {
        // Given no bearer token on the gateway: this endpoint is where a caller gets one, so the
        // authentication middleware must let the request through ([AllowAnonymous]). A 200 is the
        // unambiguous proof — an unauthenticated rejection and a rejected login are both 401.
        var response = await LoginAsync(
            PostgresFixture.MasterUserEmail, PostgresFixture.MasterUserPassword);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Body?.Data?.Token);
    }

    [FunctionalFact]
    public async Task GivenUnverifiedPerson_WhenPostAuthLogin_ThenResponseReportsEmailVerifiedFalse()
    {
        // Given an admin who never confirmed their address (FR-EV-05)
        var person = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = Seeds.UniqueEmail("unverified"), EmailVerified = false });

        // When
        var response = await LoginAsync(person.Email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Body!.Data!.EmailVerified);
    }

    [FunctionalFact]
    public async Task GivenVerifiedPerson_WhenPostAuthLogin_ThenResponseReportsEmailVerifiedTrue()
    {
        // Given an admin who confirmed their address
        var person = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = Seeds.UniqueEmail("verified") });

        // When
        var response = await LoginAsync(person.Email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body!.Data!.EmailVerified);
    }

    [FunctionalFact]
    public async Task GivenTheHashGateIsSaturated_WhenPostLogin_ThenServiceUnavailableRatherThanServerError()
    {
        // Threat Model TH-03, end to end. The unit tests prove the gate counts and refuses; this
        // proves it is wired into the request path and that its refusal reaches the caller as a load
        // condition rather than as a fault. Without the exception filter this answers 500, which is
        // both wrong and the shape an operator would page on.
        //
        // The gate is static, and the host under test runs in this process, so configuring it here
        // configures the one the API uses. Functional tests share a collection and so run one at a
        // time; the original bound is restored either way.
        var email = Seeds.UniqueEmail("saturated");
        await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email });

        var release = new TaskCompletionSource();
        var holding = new TaskCompletionSource();

        var original = PasswordHashGate.Shared;
        var saturated = new PasswordHashGate(1, TimeSpan.FromMilliseconds(100));

        PasswordHashGate.Shared = saturated;

        var holder = saturated.RunAsync(async () =>
        {
            holding.SetResult();

            await release.Task;
        });

        try
        {
            await holding.Task;

            // When the only permit is taken
            var response = await LoginAsync(email);

            // Then
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains(AuthMessages.AuthenticationTemporarilyUnavailable, response.Body!.Errors);
        }
        finally
        {
            release.SetResult();
            await holder;

            PasswordHashGate.Shared = original;
        }

        // Then — and the endpoint works again once the gate drains, so saturation is not a latch
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email)).StatusCode);
    }

    private static readonly Expression<Func<AuditLog, bool>> s_isShedLogin = x =>
        x.Action == nameof(LoginCommand) && x.FailureReason == AuthMessages.AuthenticationTemporarilyUnavailable;

    [FunctionalFact]
    public async Task GivenTheHashGateShedsLogins_WhenDetectingSecuritySignals_ThenSheddingIsRaisedFromTheTrail()
    {
        // #201, end to end and without hand-seeding: each shed login must leave an audit entry with the
        // canonical reason, and the TH-03 signal counts exactly those. Before, the exception passed
        // through the audit decorator, nothing was written, and the signal could never fire.
        var email = Seeds.UniqueEmail("shed-signal");
        await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email });

        // A shed leaves no account on its audit row (the login is refused before anyone is resolved),
        // so the rows cannot be scoped to this test's account, and a time window also catches the
        // shed rows a neighbouring test wrote a moment earlier. The collection runs one test at a
        // time, so the rows already there are the baseline and this test's own are what is added.
        await using var baselineContext = db.CreateContext();
        var shedBefore = await baselineContext.AuditLogs.AsNoTracking().CountAsync(s_isShedLogin);

        var release = new TaskCompletionSource();
        var holding = new TaskCompletionSource();

        var original = PasswordHashGate.Shared;
        var saturated = new PasswordHashGate(1, TimeSpan.FromMilliseconds(100));

        PasswordHashGate.Shared = saturated;

        var holder = saturated.RunAsync(async () =>
        {
            holding.SetResult();

            await release.Task;
        });

        const int sheds = 3;

        try
        {
            await holding.Task;

            for (var i = 0; i < sheds; i++)
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, (await LoginAsync(email)).StatusCode);
            }
        }
        finally
        {
            release.SetResult();
            await holder;

            PasswordHashGate.Shared = original;
        }

        await using var context = db.CreateContext();

        var shedEntries = await context.AuditLogs.AsNoTracking()
            .Where(s_isShedLogin)
            .OrderByDescending(x => x.Id)
            .ToListAsync();

        Assert.Equal(shedBefore + sheds, shedEntries.Count);
        Assert.All(shedEntries.Take(sheds), entry => Assert.False(entry.Succeeded));

        // When the detector reads the trail the API itself wrote, with the threshold at what was shed
        var handler = new DetectSecuritySignalsQueryHandler(
            new EfRepository<AuditLog, long>(context),
            new EfRepository<Person, long>(context),
            new DataRetentionOptions
            {
                MonitoringWindow = TimeSpan.FromMinutes(5),
                RefusalThreshold = sheds
            });

        var signals = await handler.HandleAsync(new DetectSecuritySignalsQuery());

        // Then
        Assert.Contains(
            signals.Data!.Signals,
            signal => signal.Kind == DetectSecuritySignalsQueryHandler.CredentialVerificationShedding);
    }

    [FunctionalFact]
    public async Task GivenTheHashGateShedsTheTenthAttempt_WhenPostLogin_ThenTheAccountIsLockedAndUnlocksByItself()
    {
        // Given nine failures, seeded rather than sent: the nine that matter here are the count, not
        // nine hashes
        var email = Seeds.UniqueEmail("shed-tenth");
        var person = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email });

        await using (var seed = db.CreateContext())
        {
            await seed.Persons.Where(x => x.Id == person.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.FailedLoginAttempts, 9));
        }

        var release = new TaskCompletionSource();
        var holding = new TaskCompletionSource();

        var original = PasswordHashGate.Shared;
        var saturated = new PasswordHashGate(1, TimeSpan.FromMilliseconds(100));

        PasswordHashGate.Shared = saturated;

        var holder = saturated.RunAsync(async () =>
        {
            holding.SetResult();

            await release.Task;
        });

        try
        {
            await holding.Task;

            // When the tenth attempt reserves its slot and the gate sheds it
            var response = await LoginAsync(email);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally
        {
            release.SetResult();
            await holder;

            PasswordHashGate.Shared = original;
        }

        // Then the row is locked for the usual period, with the counter folded into the lock
        await using (var context = db.CreateContext())
        {
            var stored = await context.Persons.SingleAsync(x => x.Id == person.Id);

            Assert.NotNull(stored.LockedOutUntil);
            Assert.True(stored.LockedOutUntil > DateTime.UtcNow);
            Assert.Equal(0, stored.FailedLoginAttempts);
        }

        // Then — the correct password is refused while the lock holds
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(email)).StatusCode);

        // Then — and once it has expired, the correct password signs in
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == person.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LockedOutUntil, DateTime.UtcNow.AddMinutes(-1)));
        }

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email)).StatusCode);
    }

    [FunctionalFact]
    public async Task GivenARowStuckAtTheLimitWithNoLock_WhenPostLogin_ThenItIsLockedAndUnlocksByItself()
    {
        // Given a row left at the limit with no lockout date, as an older instance or a lowered limit can
        var email = Seeds.UniqueEmail("stuck");
        var person = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email });

        await using (var seed = db.CreateContext())
        {
            await seed.Persons.Where(x => x.Id == person.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.FailedLoginAttempts, 10));
        }

        // When an attempt is made
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(email, "Wr0ng-Password!")).StatusCode);

        // Then the reservation locks the row and resets the counter
        await using (var context = db.CreateContext())
        {
            var stored = await context.Persons.SingleAsync(x => x.Id == person.Id);

            Assert.NotNull(stored.LockedOutUntil);
            Assert.True(stored.LockedOutUntil > DateTime.UtcNow);
            Assert.Equal(0, stored.FailedLoginAttempts);

            await context.Persons.Where(x => x.Id == person.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LockedOutUntil, DateTime.UtcNow.AddMinutes(-1)));
        }

        // Then — and after the lock expires, the correct password signs in
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email)).StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAnAddressFreedByADeletedAdmin_WhenItsNewHolderLogsIn_ThenTheyAreAuthenticated()
    {
        // FR-PE-09 keeps addresses unique among live persons only, so a deleted admin awaiting
        // anonymisation and the admin who took the address over can both be stored. The lookup must
        // resolve the live one; resolving the deleted one refused the new holder until the old row
        // was anonymised, months later.
        // Both rows share the seed's default password, so the password cannot tell them apart: the test
        // still discriminates because resolving the deleted row answers 401 (a deleted person cannot
        // sign in), not 200.
        var email = Seeds.UniqueEmail("reused-admin");
        await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email, IsDeleted = true });
        var current = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { Email = email });

        // When
        var response = await LoginAsync(email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(response.Body!.Data!.Token));

        await using var context = db.CreateContext();
        var stored = await context.Persons.FirstAsync(x => x.Id == current.Id);
        Assert.Equal(0, stored.FailedLoginAttempts);
    }

    [FunctionalFact]
    public async Task GivenAnAddressFreedByADeletedUser_WhenItsNewHolderLogsIn_ThenTheyAreAuthenticated()
    {
        // The per-scope half of the same rule.
        var scope = await Seeds.ScopeAsync(db);
        var email = Seeds.UniqueEmail("reused-user");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, IsDeleted = true, MemberOf = scope });
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        // When
        var response = await LoginAsync(email, scopeId: scope.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(response.Body!.Data!.Token));
    }

    // AF-11e's exception (FR-BI-03, FR-BI-12): a customer signs in before their first scope exists.

    [FunctionalFact]
    public async Task GivenAScopeAdminWithACustomerAccountAndNoScope_WhenSigningIn_ThenATokenIsIssued()
    {
        // Given
        var email = Seeds.UniqueEmail("customer");
        var holder = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = email });
        await using (var context = db.CreateContext())
        {
            context.CustomerAccounts.Add(new CustomerAccount { PersonId = holder.Id });
            await context.SaveChangesAsync();
        }

        // When
        var response = await LoginAsync(email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var claims = ClaimsOf(response.Body!.Data!.Token!);
        Assert.True(claims.HoldsCustomerAccount);
        Assert.Empty(claims.OwnedScopeIds);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdminWithoutAccountOrScope_WhenSigningIn_ThenInvalidCredentials()
    {
        // Given
        var email = Seeds.UniqueEmail("scopeless");
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = email });

        // When
        var response = await LoginAsync(email);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // FR-BI-22: a scope billed to a Suspended account (AF-11e, AF-11j).

    private async Task<(CustomerAccount Account, Scope Scope)> SuspendedScopeAsync()
    {
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        return (account, await CustomerSeeds.BilledScopeAsync(db, account));
    }

    [FunctionalFact]
    public async Task GivenAUserInASuspendedScope_WhenSigningIn_Then402AppUnavailable()
    {
        // Given
        var (_, scope) = await SuspendedScopeAsync();
        var email = Seeds.UniqueEmail("user");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        // When
        var response = await LoginAsync(email, scopeId: scope.PublicId);

        // Then — no token, and no word of billing
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AppUnavailable], response.Body!.Errors);
        Assert.Null(response.Body.Data);
    }

    [FunctionalFact]
    public async Task GivenAUserInASuspendedScope_WhenTheWrongPasswordIsGiven_ThenTheUsual401()
    {
        // Given
        var (_, scope) = await SuspendedScopeAsync();
        var email = Seeds.UniqueEmail("user");
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        // When
        var response = await LoginAsync(email, password: "Wr0ng-Pass!", scopeId: scope.PublicId);

        // Then — AF-11b, the attempt counted as any other
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal([AuthMessages.InvalidCredentials], response.Body!.Errors);
        await using var context = db.CreateContext();
        Assert.Equal(1, (await context.Persons.AsNoTracking().SingleAsync(x => x.Id == person.Id)).FailedLoginAttempts);
    }

    [FunctionalFact]
    public async Task GivenTheHolder_WhenSigningIn_ThenTheSuspendedScopesAreClaimed()
    {
        // Given
        var (account, scope) = await SuspendedScopeAsync();
        var holder = await CustomerSeeds.HolderAsync(db, account);

        // When
        var response = await LoginAsync(holder.Email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var claims = ClaimsOf(response.Body!.Data!.Token!);
        Assert.Equal([scope.PublicId], claims.OwnedScopeIds);
        Assert.True(claims.HoldsCustomerAccount);
    }

    [FunctionalFact]
    public async Task GivenACoOwnerWithAnotherScope_WhenSigningIn_ThenOnlyTheOtherScopeIsClaimed()
    {
        // Given
        var (_, suspended) = await SuspendedScopeAsync();
        var other = await Seeds.ScopeAsync(db);
        var email = Seeds.UniqueEmail("coowner");
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = email, Owns = [suspended, other] });

        // When
        var response = await LoginAsync(email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([other.PublicId], ClaimsOf(response.Body!.Data!.Token!).OwnedScopeIds);
    }

    [FunctionalFact]
    public async Task GivenACoOwnerWithOnlySuspendedScopes_WhenSigningIn_ThenAF11e()
    {
        // Given
        var (_, suspended) = await SuspendedScopeAsync();
        var email = Seeds.UniqueEmail("coowner");
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = email, Owns = [suspended] });

        // When
        var response = await LoginAsync(email);

        // Then — the uniform 401
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal([AuthMessages.InvalidCredentials], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAPastDueAccount_WhenItsUsersSignIn_ThenTheyAreServed()
    {
        // Given — only Suspended refuses
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.PastDue);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var userEmail = Seeds.UniqueEmail("user");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = userEmail, MemberOf = scope });
        var coOwnerEmail = Seeds.UniqueEmail("coowner");
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = coOwnerEmail, Owns = [scope] });

        // When
        var user = await LoginAsync(userEmail, scopeId: scope.PublicId);
        var coOwner = await LoginAsync(coOwnerEmail);

        // Then
        Assert.Equal(HttpStatusCode.OK, user.StatusCode);
        Assert.Equal(HttpStatusCode.OK, coOwner.StatusCode);
        Assert.Equal([scope.PublicId], ClaimsOf(coOwner.Body!.Data!.Token!).OwnedScopeIds);
    }
}
