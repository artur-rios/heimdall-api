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

// Functional tests for POST /api/auth/admin-registration (UC-69, FR-RI-22): anonymous; refused while Heimdall is
// Closed; a Heimdall code for this address creates a verified SystemAdmin with no scope and is spent with it; one
// 400 for every failure of the code; an address a live administrator holds answered 409 with the code kept; and of
// two registrations racing one code exactly one administrator. Heimdall's mode is the migration's InviteOnly; the one
// test that closes it restores it in a finally.
[Collection(nameof(FunctionalCollection))]
public class AuthControllerAdminRegistrationTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Route = "/api/auth/admin-registration";
    private const string Password = "Adm1n-Str0ng-Pass!";

    private static string UniqueEmail(string prefix) => $"{prefix}-{Guid.NewGuid():N}@test.local";

    private async Task<(RegistrationInvitation Invitation, IssuedInvitationCode Code)> SeedAsync(
        string email, Scope? scope = null, RegistrationInvitationKinds? kind = null)
    {
        var code = InvitationCode.New();
        await using var context = db.CreateContext();
        var invitation = new RegistrationInvitation
        {
            ScopeId = scope?.Id,
            Kind = kind ?? (scope?.Id is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser),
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
        string email, string? code, string name = "New Admin", string password = Password) =>
        PostAsync(Route, new { name, email, password, invitationCode = code });

    private static List<string> Strings(JsonElement body, string property) =>
        [.. body.GetProperty(property).EnumerateArray().Select(x => x.GetString()!)];

    private async Task<RegistrationInvitation> InvitationAsync(RegistrationInvitation invitation)
    {
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AsNoTracking().SingleAsync(x => x.Id == invitation.Id);
    }

    private async Task<List<Person>> PersonsAsync(string email)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AsNoTracking().Include(x => x.ScopeMembership).Include(x => x.ScopeOwnerships)
            .Where(x => x.Email.ToLower() == email.ToLower())
            .ToListAsync();
    }

    private static void AssertNothingSpentOrCharged(RegistrationInvitation invitation)
    {
        Assert.Null(invitation.UsedAt);
        Assert.Null(invitation.RegisteredPersonPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    [FunctionalFact]
    public async Task GivenAValidHeimdallCode_WhenRegisteringAsAdmin_ThenVerifiedSystemAdminCreated()
    {
        // Given, with no token at all
        var email = UniqueEmail("new-admin");
        var (seeded, code) = await SeedAsync(email);

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then — the answer
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal([AuthMessages.AccountCreated], Strings(body, "messages"));
        var personId = body.GetProperty("data").GetProperty("personId").GetGuid();

        // And a verified SystemAdmin with no scope, its legal basis the deployment default (NFR-23)
        var person = Assert.Single(await PersonsAsync(email));
        Assert.Equal(personId, person.PublicId);
        Assert.Equal((long)Roles.SystemAdmin, person.RoleId);
        Assert.True(person.EmailVerified);
        Assert.Null(person.ScopeId);
        Assert.Null(person.ScopeMembership);
        Assert.Empty(person.ScopeOwnerships);
        Assert.Equal((int)LegalBasisRecorder.DefaultBasis, person.LegalBasis);
        Assert.Equal(LegalBasisRecorder.CurrentPrivacyNoticeVersion, person.PrivacyNoticeVersion);

        // And the code spent for it
        var invitation = await InvitationAsync(seeded);
        Assert.NotNull(invitation.UsedAt);
        Assert.Equal(personId, invitation.RegisteredPersonPublicId);

        // And the audit entry names the created administrator, the only thing tying an anonymous entry to it (NFR-09)
        await using var context = db.CreateContext();
        var entry = await context.AuditLogs.AsNoTracking()
            .SingleAsync(x => x.Action == nameof(RegisterAdminCommand) && x.TargetId == personId);
        Assert.True(entry.Succeeded);
        Assert.Null(entry.ActorPersonId);
    }

    [FunctionalFact]
    public async Task GivenACreatedAdmin_WhenLoggingIn_ThenTokenIssued()
    {
        // Given
        var email = UniqueEmail("admin-login");
        var (_, code) = await SeedAsync(email);
        Assert.Equal(HttpStatusCode.Created, (await RegisterAsync(email, code.Display)).Status);

        // When — an administrator signs in with credentials only
        var (status, body) = await PostAsync("/api/auth/login", new { email, password = Password });

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([AuthMessages.LoginSuccessful], Strings(body, "messages"));
        Assert.False(string.IsNullOrEmpty(body.GetProperty("data").GetProperty("token").GetString()));
    }

    [FunctionalFact]
    public async Task GivenHeimdallClosed_WhenRegisteringAsAdmin_ThenForbidden()
    {
        // Given — Heimdall closed, and a code the closed mode must not look at (another address would be charged)
        var (seeded, code) = await SeedAsync(UniqueEmail("closed"));
        var stranger = UniqueEmail("stranger");
        SystemSettings original;

        await using (var context = db.CreateContext())
        {
            original = await context.SystemSettings.AsNoTracking().SingleAsync();
            await context.SystemSettings.ExecuteUpdateAsync(set => set
                .SetProperty(x => x.RegistrationMode, RegistrationModes.Closed));
        }

        try
        {
            // When
            var (status, body) = await RegisterAsync(stranger, code.Display);

            // Then
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal([AuthMessages.AdminRegistrationClosed], Strings(body, "errors"));
            Assert.Empty(await PersonsAsync(stranger));
            AssertNothingSpentOrCharged(await InvitationAsync(seeded));
        }
        finally
        {
            await using var context = db.CreateContext();
            await context.SystemSettings.ExecuteUpdateAsync(set => set
                .SetProperty(x => x.RegistrationMode, original.RegistrationMode)
                .SetProperty(x => x.UpdatedAt, original.UpdatedAt));
        }
    }

    [FunctionalFact]
    public async Task GivenAScopeCode_WhenRegisteringAsAdmin_ThenInvalidCode()
    {
        // Given — an invitation to a scope, for this very address
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = UniqueEmail("scope-invitee");
        var (seeded, code) = await SeedAsync(email, scope);

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        Assert.Empty(await PersonsAsync(email));
        AssertNothingSpentOrCharged(await InvitationAsync(seeded));
    }

    [FunctionalTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NOT-A-CODE")]
    public async Task GivenNoCodeOrAMalformedOne_WhenRegisteringAsAdmin_ThenInvalidCode(string? code)
    {
        // Given
        var email = UniqueEmail("no-code");

        // When
        var (status, body) = await RegisterAsync(email, code);

        // Then — AF-69b: a missing code answers as an invalid one
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        Assert.Empty(await PersonsAsync(email));
    }

    [FunctionalFact]
    public async Task GivenTheWrongAddress_WhenRegisteringAsAdmin_ThenInvalidCodeAndOneAttemptCharged()
    {
        // Given
        var (seeded, code) = await SeedAsync(UniqueEmail("invited-admin"));
        var guess = UniqueEmail("guess");

        // When
        var (status, body) = await RegisterAsync(guess, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        var invitation = await InvitationAsync(seeded);
        Assert.Equal(1, invitation.FailedAttempts);
        Assert.Null(invitation.UsedAt);
        Assert.Empty(await PersonsAsync(guess));
    }

    [FunctionalFact]
    public async Task GivenFiveWrongAddresses_WhenTheRightOneIsTried_ThenInvalid()
    {
        // Given
        var email = UniqueEmail("exhausted-admin");
        var (seeded, code) = await SeedAsync(email);

        for (var i = 0; i < RegistrationInvitation.MaxFailedAttempts; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await RegisterAsync(UniqueEmail("guess"), code.Display)).Status);
        }

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        Assert.Empty(await PersonsAsync(email));
        Assert.Equal(RegistrationInvitation.MaxFailedAttempts, (await InvitationAsync(seeded)).FailedAttempts);
    }

    [FunctionalFact]
    public async Task GivenTheInvitedAddressInOtherCase_WhenRegisteringAsAdmin_ThenCreatedAndNoAttemptCharged()
    {
        // Given
        var email = UniqueEmail("Mixed.Admin");
        var (seeded, code) = await SeedAsync(email);

        // When
        var (status, _) = await RegisterAsync(email.ToUpperInvariant(), code.Display.ToLowerInvariant());

        // Then
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Single(await PersonsAsync(email));
        var invitation = await InvitationAsync(seeded);
        Assert.Equal(0, invitation.FailedAttempts);
        Assert.NotNull(invitation.UsedAt);
    }

    [FunctionalTheory]
    [InlineData(Roles.SystemAdmin)]
    [InlineData(Roles.ScopeAdmin)]
    public async Task GivenAnAdministratorHoldsTheAddress_WhenRegisteringAsAdmin_ThenConflictAndCodeNotSpent(Roles role)
    {
        // Given
        var email = UniqueEmail("held");
        var (seeded, code) = await SeedAsync(email);
        await Seeds.PersonAsync(db, role, new PersonOptions { Email = email.ToUpperInvariant() });

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([AuthMessages.AddressAlreadyRegistered], Strings(body, "errors"));
        Assert.Single(await PersonsAsync(email));
        AssertNothingSpentOrCharged(await InvitationAsync(seeded));
    }

    [FunctionalFact]
    public async Task GivenAMalformedName_WhenRegisteringAsAdmin_ThenBadRequestWithItsMessageAndTheCodeNotLookedAt()
    {
        // Given
        var email = UniqueEmail("malformed");
        var (seeded, code) = await SeedAsync(email);

        // When
        var (status, body) = await RegisterAsync(UniqueEmail("guess"), code.Display, name: "");

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(PersonMessages.NameRequired, Strings(body, "errors"));
        AssertNothingSpentOrCharged(await InvitationAsync(seeded));
    }

    [FunctionalFact]
    public async Task GivenOneCode_WhenTwoAdminRegistrationsRaceIt_ThenExactlyOneAdministratorExists()
    {
        // Given
        var email = UniqueEmail("admin-race");
        var (seeded, code) = await SeedAsync(email);

        // When
        var results = await Task.WhenAll(
            RegisterAsync(email, code.Display),
            RegisterAsync(email.ToUpperInvariant(), code.Display));

        // Then — one 201, one 400, one administrator, and the code spent for them
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.BadRequest], results.Select(x => x.Status).Order().ToList());
        var person = Assert.Single(await PersonsAsync(email));
        Assert.Equal(person.PublicId, (await InvitationAsync(seeded)).RegisteredPersonPublicId);
    }

    [FunctionalFact]
    public async Task GivenACustomerCode_WhenUsedForAdminRegistration_Then400InvitationCodeInvalidAndNoPerson()
    {
        // Given — Review Focus 1: a customer's code, for this very address (FR-RI-25)
        var email = UniqueEmail("customer-invitee");
        var (seeded, code) = await SeedAsync(email, kind: RegistrationInvitationKinds.Customer);

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        Assert.Empty(await PersonsAsync(email));
        AssertNothingSpentOrCharged(await InvitationAsync(seeded));
    }
}
