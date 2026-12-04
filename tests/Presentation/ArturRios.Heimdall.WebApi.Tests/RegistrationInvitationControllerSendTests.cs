using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/scopes/{id}/registration-invitations and POST /api/system/registration-invitations
// (UC-64, FR-RI-12 to FR-RI-15): the actors each route admits, the outcomes by name on the wire, rows stored with
// only the code's digest and never the code in the answer, and one audit entry per invitation sent. The order of
// checks and every outcome are the handler's and are unit-tested there. Heimdall's mode is the migration's
// InviteOnly throughout; no test here changes it.
[Collection(nameof(FunctionalCollection))]
public class RegistrationInvitationControllerSendTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string HeimdallRoute = "/api/system/registration-invitations";

    private static string ScopeRoute(Guid scopeId) => $"/api/scopes/{scopeId}/registration-invitations";

    private static string NewAddress() => $"invitee-{Guid.NewGuid():N}@test.local";

    // A Heimdall send names its kind (FR-RI-25): a System Admin's here, as before kinds existed.
    private Task<HttpOutput<DataOutput<SendRegistrationInvitationsCommandOutput?>?>> SendAsync(
        string route, params string[] emails) =>
        route == HeimdallRoute
            ? SendBodyAsync(route, new { emails, kind = "systemAdmin" })
            : SendBodyAsync(route, new { emails });

    private Task<HttpOutput<DataOutput<SendRegistrationInvitationsCommandOutput?>?>> SendBodyAsync(
        string route, object body) =>
        Gateway.PostAsync<DataOutput<SendRegistrationInvitationsCommandOutput?>>(route, body);

    private Task<Scope> InviteOnlyScopeAsync() =>
        Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });

    private async Task<List<RegistrationInvitation>> StoredAsync(params string[] emails)
    {
        var addresses = emails.Select(email => email.ToLowerInvariant()).ToList();
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AsNoTracking()
            .Where(x => addresses.Contains(x.Email.ToLower()))
            .ToListAsync();
    }

    [FunctionalFact]
    public async Task GivenASystemAdmin_WhenSendingToAnInviteOnlyScope_ThenOkWithOutcomesByNameAndNoCode()
    {
        // Given
        var scope = await InviteOnlyScopeAsync();
        var email = NewAddress();
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.Client.PostAsJsonAsync(
            ScopeRoute(scope.PublicId), new { emails = new[] { email, "not-an-address" }, lifetimeInSeconds = 3600 });

        // Then the wire carries each outcome by name, and the new invitation's id and expiry, but no code
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.Equal(RegistrationInvitationMessages.InvitationsProcessed, document.RootElement.GetProperty("messages")[0].GetString());
        var results = document.RootElement.GetProperty("data").GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());
        Assert.Equal(email, results[0].GetProperty("email").GetString());
        Assert.Equal("Sent", results[0].GetProperty("outcome").GetString());
        Assert.Equal("Invalid", results[1].GetProperty("outcome").GetString());
        Assert.False(results[0].TryGetProperty("code", out _));

        var stored = Assert.Single(await StoredAsync(email));
        Assert.Equal(stored.PublicId, results[0].GetProperty("invitationId").GetGuid());
        Assert.Equal(stored.ExpiresAt, results[0].GetProperty("expiresAt").GetDateTime(), TimeSpan.FromMilliseconds(1));
        Assert.Equal(TimeSpan.FromHours(1), stored.ExpiresAt - stored.CreatedAt);
        Assert.Equal(scope.Id, stored.ScopeId);
        Assert.Matches("^[0-9a-f]{64}$", stored.CodeHash);
        Assert.DoesNotContain(stored.CodeHash, body);
    }

    [FunctionalFact]
    public async Task GivenAnOwningScopeAdmin_WhenSending_ThenSentAndTheOwnerIsRecordedAsTheSender()
    {
        // Given
        var scope = await InviteOnlyScopeAsync();
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "owner", Owns = [scope] });
        var email = NewAddress();
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await SendAsync(ScopeRoute(scope.PublicId), email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(InvitationSendOutcomes.Sent, Assert.Single(response.Body!.Data!.Results).Outcome);
        Assert.Equal(owner.Id, Assert.Single(await StoredAsync(email)).InvitedByPersonId);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdminOfAnotherScope_WhenSending_ThenForbiddenAndNothingStored()
    {
        // Given
        var scope = await InviteOnlyScopeAsync();
        var other = await InviteOnlyScopeAsync();
        var stranger = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "stranger", Owns = [other] });
        var email = NewAddress();
        Authorize(TestTokens.For(stranger.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await SendAsync(ScopeRoute(scope.PublicId), email);

        // Then (AF-64e)
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(ScopeMessages.NotScopeOwner, response.Body!.Errors);
        Assert.Empty(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenSendingToAScope_ThenForbiddenAndNothingStored()
    {
        // Given
        var scope = await InviteOnlyScopeAsync();
        var email = NewAddress();
        Authorize(TestTokens.ForRole((int)Roles.User));

        // When
        var response = await SendAsync(ScopeRoute(scope.PublicId), email);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenSendingToAScope_ThenUnauthorized()
    {
        // Given
        var scope = await InviteOnlyScopeAsync();

        // When
        var response = await SendAsync(ScopeRoute(scope.PublicId), NewAddress());

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAMissingScope_WhenSending_ThenNotFound()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SendAsync(ScopeRoute(Guid.NewGuid()), NewAddress());

        // Then (AF-64d)
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(ScopeMessages.ScopeNotFound, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAScopeOpenWithoutInvites_WhenSending_ThenConflictAndNothingStored()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites });
        var email = NewAddress();
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SendAsync(ScopeRoute(scope.PublicId), email);

        // Then (AF-64f)
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(RegistrationInvitationMessages.InvitationsNotAccepted, response.Body!.Errors);
        Assert.Empty(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenALifetimeOutOfBounds_WhenSending_ThenBadRequest()
    {
        // Given
        var scope = await InviteOnlyScopeAsync();
        var email = NewAddress();
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.PostAsync<DataOutput<SendRegistrationInvitationsCommandOutput?>>(
            ScopeRoute(scope.PublicId), new { emails = new[] { email }, lifetimeInSeconds = 3599 });

        // Then (AF-64c)
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(RegistrationInvitationMessages.LifetimeOutOfRange, response.Body!.Errors);
        Assert.Empty(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenASystemAdmin_WhenSendingToHeimdall_ThenAHeimdallInvitationIsStored()
    {
        // Given Heimdall's InviteOnly, which the migration sets
        var email = NewAddress();
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SendAsync(HeimdallRoute, email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = Assert.Single(response.Body!.Data!.Results);
        Assert.Equal(InvitationSendOutcomes.Sent, result.Outcome);
        var stored = Assert.Single(await StoredAsync(email));
        Assert.Null(stored.ScopeId);
        Assert.Equal(stored.PublicId, result.InvitationId);
    }

    [FunctionalFact]
    public async Task GivenAnExistingAdministratorsAddress_WhenSendingToHeimdall_ThenAlreadyRegistered()
    {
        // Given
        var admin = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "admin" });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SendAsync(HeimdallRoute, admin.Email.ToUpperInvariant());

        // Then
        Assert.Equal(InvitationSendOutcomes.AlreadyRegistered, Assert.Single(response.Body!.Data!.Results).Outcome);
        Assert.Empty(await StoredAsync(admin.Email));
    }

    [FunctionalTheory]
    [InlineData(Roles.ScopeAdmin)]
    [InlineData(Roles.User)]
    public async Task GivenANonSystemAdmin_WhenSendingToHeimdall_ThenForbiddenAndNothingStored(Roles role)
    {
        // Given
        var email = NewAddress();
        Authorize(TestTokens.ForRole((int)role));

        // When
        var response = await SendAsync(HeimdallRoute, email);

        // Then (AF-64e)
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenSendingToHeimdall_ThenUnauthorized()
    {
        // When
        var response = await SendAsync(HeimdallRoute, NewAddress());

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenTwoSentAddresses_WhenSending_ThenEachInvitationIsAuditedAsItsOwnEntry()
    {
        // Given
        var scope = await InviteOnlyScopeAsync();
        var admin = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "sysadmin" });
        Authorize(TestTokens.For(admin.PublicId, (int)Roles.SystemAdmin));

        // When
        var response = await SendAsync(ScopeRoute(scope.PublicId), NewAddress(), NewAddress(), "not-an-address");

        // Then (FR-RI-15) the command's own entry, and one per invitation sent with the invitation as target
        var sentIds = response.Body!.Data!.Results
            .Where(result => result.Outcome == InvitationSendOutcomes.Sent)
            .Select(result => result.InvitationId)
            .ToList();
        Assert.Equal(2, sentIds.Count);
        await using var context = db.CreateContext();
        var entries = await context.AuditLogs.AsNoTracking()
            .Where(x => x.ActorPersonId == admin.PublicId && x.Succeeded)
            .Select(x => new { x.Action, x.TargetId })
            .ToListAsync();
        Assert.Single(entries, x => x.Action == nameof(SendRegistrationInvitationsCommand));
        var sent = entries.Where(x => x.Action == RegistrationInvitationAuditActions.Sent).Select(x => x.TargetId);
        Assert.Equal(sentIds.Order(), sent.Order());
    }

    // FR-RI-25: the kind is required for Heimdall, refused for a scope, and a customer's may carry a free plan.

    [FunctionalFact]
    public async Task GivenNoKind_WhenSendingToHeimdall_ThenBadRequestKindRequiredAndNothingStored()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var email = NewAddress();

        // When
        var response = await SendBodyAsync(HeimdallRoute, new { emails = new[] { email } });

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(RegistrationInvitationMessages.KindRequired, response.Body!.Errors);
        Assert.Empty(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenACustomerKindWithGrowthUntilNextYear_WhenSendingToHeimdall_ThenTheGrantIsStored()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var email = NewAddress();
        var until = DateTime.UtcNow.AddYears(1);

        // When
        var response = await SendBodyAsync(HeimdallRoute, new
        {
            emails = new[] { email },
            kind = "customer",
            complimentaryPlan = "growth",
            complimentaryUntil = until
        });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = Assert.Single(await StoredAsync(email));
        Assert.Equal(RegistrationInvitationKinds.Customer, stored.Kind);
        Assert.Null(stored.ScopeId);
        Assert.Equal(Plan.GrowthId, stored.ComplimentaryPlanId);
        Assert.Equal(until, stored.ComplimentaryUntil!.Value, TimeSpan.FromMilliseconds(1));
    }

    // A date with no offset — what a datetime-local input sends — is taken as UTC, as the API's other instants are.
    [FunctionalFact]
    public async Task GivenAFreePlanEndWithNoOffset_WhenSendingToHeimdall_ThenItIsStoredAsUtc()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var email = NewAddress();

        // When
        var response = await SendBodyAsync(HeimdallRoute, new
        {
            emails = new[] { email },
            kind = "customer",
            complimentaryPlan = "growth",
            complimentaryUntil = "2099-01-31T23:59:59"
        });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = Assert.Single(await StoredAsync(email));
        Assert.Equal(new DateTime(2099, 1, 31, 23, 59, 59, DateTimeKind.Utc), stored.ComplimentaryUntil!.Value.ToUniversalTime());
    }

    [FunctionalFact]
    public async Task GivenAKind_WhenSendingToAScope_ThenBadRequestKindNotAllowed()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var scope = await InviteOnlyScopeAsync();
        var email = NewAddress();

        // When
        var response = await SendBodyAsync(ScopeRoute(scope.PublicId), new { emails = new[] { email }, kind = "customer" });

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(RegistrationInvitationMessages.KindNotAllowed, response.Body!.Errors);
        Assert.Empty(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenAConfirmedWaitingListEntry_WhenACustomerInvitationIsSent_ThenItIsMarkedInvited()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var email = NewAddress();
        await using (var context = db.CreateContext())
        {
            context.WaitingListEntries.Add(new WaitingListEntry
            {
                Email = email,
                ConfirmationTokenHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
                CreatedAt = DateTime.UtcNow.AddDays(-2),
                LastEmailSentAt = DateTime.UtcNow.AddDays(-2),
                ConfirmedAt = DateTime.UtcNow.AddDays(-2),
                PrivacyNoticeVersion = "1.5"
            });
            await context.SaveChangesAsync();
        }

        // When
        var response = await SendBodyAsync(HeimdallRoute, new { emails = new[] { email.ToUpperInvariant() }, kind = "customer" });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var reader = db.CreateContext();
        var entry = await reader.WaitingListEntries.AsNoTracking().SingleAsync(x => x.Email == email);
        Assert.NotNull(entry.InvitedAt);
    }
}
