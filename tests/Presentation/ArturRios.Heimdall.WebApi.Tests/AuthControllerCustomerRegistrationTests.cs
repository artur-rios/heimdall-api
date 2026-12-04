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

// Functional tests for POST /api/auth/customer-registration (UC-74, FR-BI-03): anonymous; refused while Heimdall is
// Closed; a customer code for this address creates a verified ScopeAdmin with no scope and a customer account, spends
// the code and deletes the address's waiting-list entry, all in one transaction; another kind's code is 400; an
// address an administrator holds is 409. The one test that closes Heimdall restores its mode in a finally.
[Collection(nameof(FunctionalCollection))]
public class AuthControllerCustomerRegistrationTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Route = "/api/auth/customer-registration";
    private const string Password = "Cust0mer-Str0ng-Pass!";

    private static string UniqueEmail(string prefix) => $"{prefix}-{Guid.NewGuid():N}@test.local";

    private async Task<(RegistrationInvitation Invitation, IssuedInvitationCode Code)> SeedAsync(
        string email, RegistrationInvitationKinds kind = RegistrationInvitationKinds.Customer, long? planId = null,
        DateTime? until = null)
    {
        var code = InvitationCode.New();
        await using var context = db.CreateContext();
        var invitation = new RegistrationInvitation
        {
            Kind = kind,
            ComplimentaryPlanId = planId,
            ComplimentaryUntil = until,
            Email = email,
            CodeHash = code.Hash,
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return (invitation, code);
    }

    private static void AsEndUser(HttpRequestMessage request)
    {
        request.Headers.Add(AuthRateLimitPartition.CallerKeyHeader, PostgresFixture.TrustedCallerKey);
        request.Headers.Add(
            AuthRateLimitPartition.ClientAddressHeader,
            $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}");
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> RegisterAsync(string email, string? code)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = JsonContent.Create(new { name = "New Customer", email, password = Password, invitationCode = code })
        };
        AsEndUser(request);
        var response = await Gateway.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, document.RootElement.Clone());
    }

    private static List<string> Strings(JsonElement body, string property) =>
        [.. body.GetProperty(property).EnumerateArray().Select(x => x.GetString()!)];

    private async Task<List<Person>> PersonsAsync(string email)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AsNoTracking().Where(x => x.Email.ToLower() == email.ToLower()).ToListAsync();
    }

    private async Task<CustomerAccount?> AccountOfAsync(Guid personId)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.Person!.PublicId == personId);
    }

    [FunctionalFact]
    public async Task GivenACustomerCode_WhenRegistered_Then201AndAScopeAdminWithANoPlanAccount()
    {
        // Given
        var email = UniqueEmail("customer");
        var (seeded, code) = await SeedAsync(email);

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal([AuthMessages.AccountCreated], Strings(body, "messages"));
        var personId = body.GetProperty("data").GetProperty("personId").GetGuid();
        var person = Assert.Single(await PersonsAsync(email));
        Assert.Equal(personId, person.PublicId);
        Assert.Equal((long)Roles.ScopeAdmin, person.RoleId);
        Assert.True(person.EmailVerified);
        Assert.Null(person.ScopeId);
        var account = await AccountOfAsync(personId);
        Assert.NotNull(account);
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.Null(account.PlanId);

        await using var context = db.CreateContext();
        var invitation = await context.RegistrationInvitations.AsNoTracking().SingleAsync(x => x.Id == seeded.Id);
        Assert.Equal(personId, invitation.RegisteredPersonPublicId);
        var entry = await context.AuditLogs.AsNoTracking()
            .SingleAsync(x => x.Action == nameof(RegisterCustomerCommand) && x.TargetId == personId);
        Assert.True(entry.Succeeded);
        Assert.Null(entry.ActorPersonId);
    }

    [FunctionalFact]
    public async Task GivenACustomerCodeWithAGrant_WhenRegistered_ThenTheAccountIsActiveOnThatPlan()
    {
        // Given
        var email = UniqueEmail("granted");
        var until = DateTime.UtcNow.AddYears(1);
        var (_, code) = await SeedAsync(email, planId: Plan.ScaleId, until: until);

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.Created, status);
        var account = await AccountOfAsync(body.GetProperty("data").GetProperty("personId").GetGuid());
        Assert.NotNull(account);
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Equal(Plan.ScaleId, account.PlanId);
        Assert.True(account.IsComplimentary);
        Assert.Equal(until, account.ComplimentaryUntil!.Value, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenAnAdministratorCode_WhenUsedForCustomerRegistration_Then400AndNothingCreated()
    {
        // Given
        var email = UniqueEmail("admin-code");
        var (_, code) = await SeedAsync(email, RegistrationInvitationKinds.SystemAdmin);

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        Assert.Empty(await PersonsAsync(email));
    }

    [FunctionalFact]
    public async Task GivenTheAddressIsOnTheWaitingList_WhenRegistered_ThenItsEntryIsDeleted()
    {
        // Given
        var email = UniqueEmail("listed");
        var (_, code) = await SeedAsync(email);
        await using (var context = db.CreateContext())
        {
            context.WaitingListEntries.Add(new WaitingListEntry
            {
                Email = email.ToUpperInvariant(),
                ConfirmationTokenHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
                CreatedAt = DateTime.UtcNow.AddDays(-3),
                LastEmailSentAt = DateTime.UtcNow.AddDays(-3),
                ConfirmedAt = DateTime.UtcNow.AddDays(-3),
                InvitedAt = DateTime.UtcNow.AddDays(-1),
                PrivacyNoticeVersion = "1.5"
            });
            await context.SaveChangesAsync();
        }

        // When
        var (status, _) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.Created, status);
        await using var reader = db.CreateContext();
        Assert.False(await reader.WaitingListEntries.AnyAsync(x => x.Email.ToLower() == email.ToLower()));
    }

    [FunctionalFact]
    public async Task GivenHeimdallClosed_WhenRegistered_Then403SignUpClosed()
    {
        // Given
        var email = UniqueEmail("closed");
        var (_, code) = await SeedAsync(email);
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
            var (status, body) = await RegisterAsync(email, code.Display);

            // Then
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal([AuthMessages.AdminRegistrationClosed], Strings(body, "errors"));
            Assert.Empty(await PersonsAsync(email));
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
    public async Task GivenAnAdministratorHoldsTheAddress_WhenRegistered_Then409()
    {
        // Given
        var email = UniqueEmail("held");
        var (_, code) = await SeedAsync(email);
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Email = email });

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([AuthMessages.AddressAlreadyRegistered], Strings(body, "errors"));
        Assert.Single(await PersonsAsync(email));
    }

    [FunctionalFact]
    public async Task GivenTheCode_WhenRegisteredTwice_ThenTheSecondIs400()
    {
        // Given
        var email = UniqueEmail("twice");
        var (_, code) = await SeedAsync(email);
        Assert.Equal(HttpStatusCode.Created, (await RegisterAsync(email, code.Display)).Status);

        // When
        var (status, body) = await RegisterAsync(email, code.Display);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([AuthMessages.InvitationCodeInvalid], Strings(body, "errors"));
        Assert.Single(await PersonsAsync(email));
    }
}
