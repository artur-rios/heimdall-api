using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/auth/register with an invitation code (UC-68, FR-RI-20, FR-RI-21), and the
// codeless answers the scope's mode now gives (AF-47n): a verified User created and the code spent in one
// transaction, one 400 for every failure of the code, a wrong address charged first, a held address answered 409
// with the code kept, and of two registrations racing one code exactly one identity. The codes are seeded by their
// digest, since the API never returns one.
[Collection(nameof(FunctionalCollection))]
public class AuthControllerRegisterByInvitationTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Route = "/api/auth/register";
    private const string Password = "An0ther-Str0ng-Pass!";

    private static string UniqueEmail(string prefix) => $"{prefix}-{Guid.NewGuid():N}@test.local";

    private Task<Scope> ScopeAsync(RegistrationModes mode = RegistrationModes.InviteOnly) =>
        Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = mode });

    private async Task<(RegistrationInvitation Invitation, IssuedInvitationCode Code)> SeedAsync(
        Scope? scope, string email)
    {
        var code = InvitationCode.New();
        await using var context = db.CreateContext();
        var invitation = new RegistrationInvitation
        {
            ScopeId = scope?.Id,
            Kind = scope?.Id is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser,
            Email = email,
            CodeHash = code.Hash,
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return (invitation, code);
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

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string route, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(body) };
        AsEndUser(request);
        var response = await Gateway.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, document.RootElement.Clone());
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> RegisterAsync(
        Scope scope, string email, string? code, string password = Password) =>
        PostAsync(Route, new { name = "Invited Person", email, password, scopeId = scope.PublicId, invitationCode = code });

    private static List<string> Strings(JsonElement body, string property) =>
        [.. body.GetProperty(property).EnumerateArray().Select(x => x.GetString()!)];

    private async Task<RegistrationInvitation> InvitationAsync(RegistrationInvitation invitation)
    {
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AsNoTracking().SingleAsync(x => x.Id == invitation.Id);
    }

    private async Task<List<Person>> PersonsAsync(Scope scope, string email)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AsNoTracking().Include(x => x.ScopeMembership)
            .Where(x => x.ScopeId == scope.Id && x.Email.ToLower() == email.ToLower())
            .ToListAsync();
    }

    private static void AssertNothingSpentOrCharged(RegistrationInvitation invitation)
    {
        Assert.Null(invitation.UsedAt);
        Assert.Null(invitation.RegisteredPersonPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    [FunctionalTheory]
    [InlineData(RegistrationModes.InviteOnly)]
    [InlineData(RegistrationModes.OpenWithInvites)]
    public async Task GivenAValidCode_WhenRegistering_ThenVerifiedUserCreatedAndCodeSpent(RegistrationModes mode)
    {
        // Given, with no token at all
        var scope = await ScopeAsync(mode);
        var email = UniqueEmail("invited");
        var (seeded, code) = await SeedAsync(scope, email);

        // When
        var (status, body) = await RegisterAsync(scope, email, code.Display);

        // Then — the answer
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal([AuthMessages.AccountCreated], Strings(body, "messages"));
        var personId = body.GetProperty("data").GetProperty("personId").GetGuid();

        // And the User, verified, a member of the scope, with its legal basis (NFR-23)
        var person = Assert.Single(await PersonsAsync(scope, email));
        Assert.Equal(personId, person.PublicId);
        Assert.Equal((long)Roles.User, person.RoleId);
        Assert.True(person.EmailVerified);
        Assert.Equal(scope.Id, person.ScopeMembership!.ScopeId);
        Assert.Equal(LegalBasisRecorder.CurrentPrivacyNoticeVersion, person.PrivacyNoticeVersion);
        Assert.Equal((int)LegalBasisRecorder.DefaultBasis, person.LegalBasis);

        // And the code spent for it, with no confirmation flow involved
        var invitation = await InvitationAsync(seeded);
        Assert.NotNull(invitation.UsedAt);
        Assert.Equal(personId, invitation.RegisteredPersonPublicId);
        await using var context = db.CreateContext();
        Assert.False(await context.PendingRegistrations.AnyAsync(x => x.ScopeId == scope.Id));

        // And the audit entry names the created person, the only thing tying an anonymous entry to it (NFR-09)
        var entry = await context.AuditLogs.AsNoTracking()
            .SingleAsync(x => x.Action == nameof(RegisterCommand) && x.TargetId == personId);
        Assert.True(entry.Succeeded);
        Assert.Null(entry.ActorPersonId);
    }

    [FunctionalFact]
    public async Task GivenACreatedUser_WhenLoggingIn_ThenTokenIssued()
    {
        // Given
        var scope = await ScopeAsync();
        var email = UniqueEmail("login");
        var (_, code) = await SeedAsync(scope, email);
        Assert.Equal(HttpStatusCode.Created, (await RegisterAsync(scope, email, code.Display)).Status);

        // When — the password chosen at registration, with nothing confirmed in between
        var (status, body) = await PostAsync("/api/auth/login", new { email, password = Password, scopeId = scope.PublicId });

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([AuthMessages.LoginSuccessful], Strings(body, "messages"));
        Assert.False(string.IsNullOrEmpty(body.GetProperty("data").GetProperty("token").GetString()));
        Assert.True(body.GetProperty("data").GetProperty("emailVerified").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenInviteOnlyWithoutCode_WhenRegistering_ThenForbiddenByInvitationOnly()
    {
        // Given
        var scope = await ScopeAsync();
        var email = UniqueEmail("nocode");

        // When
        var (status, body) = await RegisterAsync(scope, email, null);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal([AuthMessages.RegistrationByInvitationOnly], Strings(body, "errors"));
        Assert.Empty(await PersonsAsync(scope, email));
    }

    [FunctionalFact]
    public async Task GivenOpenWithoutInvitesAndACode_WhenRegistering_ThenInvalidCode()
    {
        // Given — a code that would be valid in an accepting mode
        var scope = await ScopeAsync(RegistrationModes.OpenWithoutInvites);
        var email = UniqueEmail("nocodes-here");
        var (seeded, code) = await SeedAsync(scope, email);

        // When
        var (status, body) = await RegisterAsync(scope, email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        Assert.Empty(await PersonsAsync(scope, email));
        AssertNothingSpentOrCharged(await InvitationAsync(seeded));
    }

    [FunctionalFact]
    public async Task GivenOpenWithInvitesWithoutCode_WhenRegistering_ThenQueuedAsUC47()
    {
        // Given
        var scope = await ScopeAsync(RegistrationModes.OpenWithInvites);
        var email = UniqueEmail("queued");

        // When
        var (status, body) = await RegisterAsync(scope, email, null);

        // Then — UC-47's answer, and a pending registration rather than a person
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal([AuthMessages.RegistrationRequested], Strings(body, "messages"));
        await Poll.UntilAsync(async () =>
        {
            await using var context = db.CreateContext();
            return await context.PendingRegistrations.AnyAsync(x => x.ScopeId == scope.Id && x.Email == email);
        }, "The registration was not queued in time.");
        Assert.Empty(await PersonsAsync(scope, email));
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAClosedScopeAndACode_WhenRegistering_ThenRegistrationUnavailable(bool deleted)
    {
        // Given — a closed scope, or a deleted one whose mode still accepts invitations; another address, which a
        // look at the code would charge
        var scope = deleted
            ? await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly, IsDeleted = true })
            : await ScopeAsync(RegistrationModes.Closed);
        var (seeded, code) = await SeedAsync(scope, UniqueEmail("closed"));

        // When
        var (status, body) = await RegisterAsync(scope, UniqueEmail("stranger"), code.Display);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal([AuthMessages.RegistrationUnavailable], Strings(body, "errors"));
        AssertNothingSpentOrCharged(await InvitationAsync(seeded));
    }

    [FunctionalFact]
    public async Task GivenAnotherTargetsCode_WhenRegistering_ThenInvalidCodeAndNothingCharged()
    {
        // Given — a code of another scope and a Heimdall code, both for this address
        var scope = await ScopeAsync();
        var other = await ScopeAsync();
        var email = UniqueEmail("elsewhere");
        var (theirs, theirCode) = await SeedAsync(other, email);
        var (heimdalls, heimdallCode) = await SeedAsync(null, email);

        // When
        var (theirStatus, theirBody) = await RegisterAsync(scope, email, theirCode.Display);
        var (heimdallStatus, heimdallBody) = await RegisterAsync(scope, email, heimdallCode.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, theirStatus);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(theirBody, "errors"));
        Assert.Equal(HttpStatusCode.BadRequest, heimdallStatus);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(heimdallBody, "errors"));
        Assert.Empty(await PersonsAsync(scope, email));
        AssertNothingSpentOrCharged(await InvitationAsync(theirs));
        AssertNothingSpentOrCharged(await InvitationAsync(heimdalls));
    }

    [FunctionalFact]
    public async Task GivenTheWrongAddress_WhenRegistering_ThenInvalidCodeAndOneAttemptCharged()
    {
        // Given
        var scope = await ScopeAsync();
        var (seeded, code) = await SeedAsync(scope, UniqueEmail("invited"));
        var guess = UniqueEmail("guess");

        // When
        var (status, body) = await RegisterAsync(scope, guess, code.Display);

        // Then — the same answer as any other invalid code, and the attempt charged
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        var invitation = await InvitationAsync(seeded);
        Assert.Equal(1, invitation.FailedAttempts);
        Assert.Null(invitation.UsedAt);
        Assert.Empty(await PersonsAsync(scope, guess));
    }

    [FunctionalFact]
    public async Task GivenFiveWrongAddresses_WhenTheRightOneIsTried_ThenInvalid()
    {
        // Given
        var scope = await ScopeAsync();
        var email = UniqueEmail("exhausted");
        var (seeded, code) = await SeedAsync(scope, email);

        for (var i = 0; i < RegistrationInvitation.MaxFailedAttempts; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await RegisterAsync(scope, UniqueEmail("guess"), code.Display)).Status);
        }

        // When
        var (status, body) = await RegisterAsync(scope, email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        Assert.Empty(await PersonsAsync(scope, email));
        var invitation = await InvitationAsync(seeded);
        Assert.Equal(RegistrationInvitation.MaxFailedAttempts, invitation.FailedAttempts);
        Assert.Null(invitation.UsedAt);
    }

    [FunctionalFact]
    public async Task GivenTheInvitedAddressInOtherCase_WhenRegistering_ThenCreatedAndNoAttemptCharged()
    {
        // Given
        var scope = await ScopeAsync();
        var email = UniqueEmail("Mixed.Case");
        var (seeded, code) = await SeedAsync(scope, email);

        // When — the address in upper case, the code in lower case without hyphens
        var (status, _) = await RegisterAsync(
            scope, email.ToUpperInvariant(), code.Display.Replace("-", "").ToLowerInvariant());

        // Then
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Single(await PersonsAsync(scope, email));
        var invitation = await InvitationAsync(seeded);
        Assert.Equal(0, invitation.FailedAttempts);
        Assert.NotNull(invitation.UsedAt);
    }

    [FunctionalFact]
    public async Task GivenTheAddressTakenSinceInvitation_WhenRegistering_ThenConflictAndCodeNotSpent()
    {
        // Given — a User of the scope took the address after the invitation was sent
        var scope = await ScopeAsync();
        var email = UniqueEmail("taken");
        var (seeded, code) = await SeedAsync(scope, email);
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email.ToUpperInvariant(), MemberOf = scope });

        // When
        var (status, body) = await RegisterAsync(scope, email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([AuthMessages.AddressAlreadyRegistered], Strings(body, "errors"));
        Assert.Single(await PersonsAsync(scope, email));
        AssertNothingSpentOrCharged(await InvitationAsync(seeded));
    }

    [FunctionalFact]
    public async Task GivenOneCode_WhenTwoRegistrationsRaceIt_ThenExactlyOneIdentityExists()
    {
        // Given
        var scope = await ScopeAsync();
        var email = UniqueEmail("race");
        var (seeded, code) = await SeedAsync(scope, email);

        // When — both at once, the second in another case so neither is a byte-for-byte repeat
        var results = await Task.WhenAll(
            RegisterAsync(scope, email, code.Display),
            RegisterAsync(scope, email.ToUpperInvariant(), code.Display));

        // Then — one 201, one 400, one person, and the code spent for that person
        var statuses = results.Select(x => x.Status).Order().ToList();
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.BadRequest], statuses);
        var loser = results.Single(x => x.Status == HttpStatusCode.BadRequest);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(loser.Body, "errors"));
        var person = Assert.Single(await PersonsAsync(scope, email));
        var invitation = await InvitationAsync(seeded);
        Assert.Equal(person.PublicId, invitation.RegisteredPersonPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    [FunctionalFact]
    public async Task GivenABilledScopeAtItsLimit_WhenSigningUpByInvitation_Then403AndTheCodeIsNotSpent()
    {
        // Given (FR-BI-05)
        var (scope, _) = await CustomerSeeds.ScopeAtUserLimitAsync(
            db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = UniqueEmail("invited-late");
        var (seeded, code) = await SeedAsync(scope, email);

        // When
        var (status, body) = await RegisterAsync(scope, email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal([AuthMessages.ScopeNotAcceptingAccounts], Strings(body, "errors"));
        Assert.Empty(await PersonsAsync(scope, email));
        AssertNothingSpentOrCharged(await InvitationAsync(seeded));
    }
}
