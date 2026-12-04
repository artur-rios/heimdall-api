using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/auth/invitations/check and GET /api/auth/registration-mode (UC-67, FR-RI-18,
// FR-RI-19): both anonymous; a code valid only for its own target while that target accepts invitations; one
// answer, valid false and nothing else, for every other cause; the address never on the wire; no attempt charged;
// and a deleted scope answering Closed. The codes are seeded by their digest, since the API never returns one.
// Heimdall's mode is the migration's InviteOnly throughout; no test here changes it.
[Collection(nameof(FunctionalCollection))]
public class AuthControllerInvitationCheckTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string CheckRoute = "/api/auth/invitations/check";
    private const string ModeRoute = "/api/auth/registration-mode";

    private async Task<(RegistrationInvitation Invitation, IssuedInvitationCode Code)> SeedAsync(
        Scope? scope, DateTime? expiresAt = null, DateTime? usedAt = null, DateTime? revokedAt = null,
        int failedAttempts = 0, RegistrationInvitationKinds? kind = null)
    {
        var code = InvitationCode.New();
        await using var context = db.CreateContext();
        var invitation = new RegistrationInvitation
        {
            ScopeId = scope?.Id,
            Kind = kind ?? (scope?.Id is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser),
            Email = $"secret-address-{Guid.NewGuid():N}@test.local",
            CodeHash = code.Hash,
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddDays(1),
            UsedAt = usedAt,
            RevokedAt = revokedAt,
            FailedAttempts = failedAttempts
        };
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return (invitation, code);
    }

    private Task<Scope> ScopeAsync(RegistrationModes mode = RegistrationModes.InviteOnly) =>
        Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = mode });

    // The anonymous endpoints allow ten requests a minute per caller, and a test host has one. A request names
    // an end user's address under the suite's trusted caller key, so each is counted in a bucket of its own.
    private static void AsEndUser(HttpRequestMessage request)
    {
        request.Headers.Add(AuthRateLimitPartition.CallerKeyHeader, PostgresFixture.TrustedCallerKey);
        request.Headers.Add(
            AuthRateLimitPartition.ClientAddressHeader,
            $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}");
    }

    private Task<HttpResponseMessage> PostCheckAsync(object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, CheckRoute) { Content = JsonContent.Create(body) };
        AsEndUser(request);
        return Gateway.Client.SendAsync(request);
    }

    private async Task<JsonElement> CheckAsync(string? code, Guid? scopeId, string? kind = null)
    {
        var response = await PostCheckAsync(new { code, scopeId, kind });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Clone();
    }

    [FunctionalFact]
    public async Task GivenAValidCode_WhenChecked_ThenValidWithExpiryAndNoAddressInTheBody()
    {
        // Given, with no token at all
        var scope = await ScopeAsync();
        var expiresAt = DateTime.UtcNow.AddHours(5);
        var (invitation, code) = await SeedAsync(scope, expiresAt);

        // When the code is typed in lower case, as a person might
        var response = await PostCheckAsync(new { code = code.Display.ToLowerInvariant(), scopeId = scope.PublicId });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var data = document.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("valid").GetBoolean());
        Assert.Equal(expiresAt, data.GetProperty("expiresAt").GetDateTime(), TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(invitation.Email, body);
        Assert.DoesNotContain("secret-address", body);
        Assert.DoesNotContain(code.Hash, body);
    }

    [FunctionalFact]
    public async Task GivenAValidHeimdallCode_WhenCheckedWithoutAScope_ThenValid()
    {
        // Given
        var (_, code) = await SeedAsync(null);

        // When
        var data = await CheckAsync(code.Display, null);

        // Then
        Assert.True(data.GetProperty("valid").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenAValidCodeForScopeA_WhenCheckedForScopeB_ThenInvalid()
    {
        // Given
        var scopeA = await ScopeAsync();
        var scopeB = await ScopeAsync();
        var (_, code) = await SeedAsync(scopeA);

        // When
        var data = await CheckAsync(code.Display, scopeB.PublicId);

        // Then
        Assert.False(data.GetProperty("valid").GetBoolean());
        Assert.Null(ExpiresAtOf(data));
    }

    [FunctionalFact]
    public async Task GivenAHeimdallCode_WhenCheckedForAScope_ThenInvalid()
    {
        // Given
        var scope = await ScopeAsync();
        var (_, code) = await SeedAsync(null);

        // When
        var data = await CheckAsync(code.Display, scope.PublicId);

        // Then
        Assert.False(data.GetProperty("valid").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenAScopeCode_WhenCheckedWithoutAScope_ThenInvalid()
    {
        // Given
        var scope = await ScopeAsync();
        var (_, code) = await SeedAsync(scope);

        // When
        var data = await CheckAsync(code.Display, null);

        // Then
        Assert.False(data.GetProperty("valid").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenAValidCodeAndScopeSwitchedToOpenWithoutInvites_WhenChecked_ThenInvalidAndValidAgainWhenSwitchedBack()
    {
        // Given
        var scope = await ScopeAsync();
        var (_, code) = await SeedAsync(scope);

        // When the scope stops accepting invitations
        await SetModeAsync(scope, RegistrationModes.OpenWithoutInvites);

        // Then
        Assert.False((await CheckAsync(code.Display, scope.PublicId)).GetProperty("valid").GetBoolean());

        // And it works again when a mode that accepts them returns (FR-RI-05)
        await SetModeAsync(scope, RegistrationModes.OpenWithInvites);
        Assert.True((await CheckAsync(code.Display, scope.PublicId)).GetProperty("valid").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenCodesThatAreNotOpenOrNotCodes_WhenChecked_ThenEachIsInvalidAndNoAttemptIsCharged()
    {
        // Given used, revoked, expired and exhausted invitations, an unknown code and malformed ones
        var scope = await ScopeAsync();
        var open = await SeedAsync(scope);
        var rows = new[]
        {
            await SeedAsync(scope, usedAt: DateTime.UtcNow),
            await SeedAsync(scope, revokedAt: DateTime.UtcNow),
            await SeedAsync(scope, expiresAt: DateTime.UtcNow.AddSeconds(-1)),
            await SeedAsync(scope, failedAttempts: 5)
        };

        // When / Then
        foreach (var (_, code) in rows)
        {
            Assert.False((await CheckAsync(code.Display, scope.PublicId)).GetProperty("valid").GetBoolean());
        }

        foreach (var code in new[] { InvitationCode.New().Display, "short", "", null })
        {
            Assert.False((await CheckAsync(code, scope.PublicId)).GetProperty("valid").GetBoolean());
        }

        // And wrong-target checks of an open code charge nothing
        for (var i = 0; i < 7; i++)
        {
            await CheckAsync(open.Code.Display, Guid.NewGuid());
        }

        Assert.True((await CheckAsync(open.Code.Display, scope.PublicId)).GetProperty("valid").GetBoolean());
        await using var context = db.CreateContext();
        Assert.Equal(0, (await context.RegistrationInvitations.AsNoTracking().SingleAsync(x => x.Id == open.Invitation.Id)).FailedAttempts);
    }

    [FunctionalFact]
    public async Task GivenADeletedScope_WhenModeIsLookedUp_ThenClosed()
    {
        // Given a scope that was open and is logically deleted, and an id nobody holds
        var deleted = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithInvites, IsDeleted = true });

        // When / Then
        Assert.Equal("Closed", await ModeAsync($"?scopeId={deleted.PublicId}"));
        Assert.Equal("Closed", await ModeAsync($"?scopeId={Guid.NewGuid()}"));
    }

    [FunctionalFact]
    public async Task GivenALiveScopeAndNoScope_WhenModeIsLookedUp_ThenTheScopesAndHeimdallsModeByName()
    {
        // Given
        var scope = await ScopeAsync(RegistrationModes.OpenWithInvites);

        // When / Then
        Assert.Equal("OpenWithInvites", await ModeAsync($"?scopeId={scope.PublicId}"));
        Assert.Equal("InviteOnly", await ModeAsync(""));
    }

    private async Task<string?> ModeAsync(string query)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, ModeRoute + query);
        AsEndUser(request);
        var response = await Gateway.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").GetProperty("mode").GetString();
    }

    private async Task SetModeAsync(Scope scope, RegistrationModes mode)
    {
        await using var context = db.CreateContext();
        await context.Scopes.Where(x => x.Id == scope.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.RegistrationMode, mode));
    }

    private static DateTime? ExpiresAtOf(JsonElement data) =>
        data.TryGetProperty("expiresAt", out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetDateTime()
            : null;

    // AF-67d (FR-RI-25): a code is valid only for the kind checked; a Heimdall check is a System Admin's unless it
    // names another.

    [FunctionalFact]
    public async Task GivenACustomerCode_WhenCheckedWithoutKind_ThenNotValid()
    {
        // Given
        var (_, code) = await SeedAsync(null, kind: RegistrationInvitationKinds.Customer);

        // When
        var data = await CheckAsync(code.Display, null);

        // Then
        Assert.False(data.GetProperty("valid").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenACustomerCode_WhenCheckedAsCustomer_ThenValid()
    {
        // Given
        var (_, code) = await SeedAsync(null, kind: RegistrationInvitationKinds.Customer);

        // When
        var data = await CheckAsync(code.Display, null, "customer");

        // Then
        Assert.True(data.GetProperty("valid").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenASystemAdminCode_WhenCheckedAsCustomer_ThenNotValid()
    {
        // Given
        var (_, code) = await SeedAsync(null);

        // When
        var data = await CheckAsync(code.Display, null, "customer");

        // Then
        Assert.False(data.GetProperty("valid").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenAScopeCode_WhenCheckedAsCustomer_ThenNotValid()
    {
        // Given
        var scope = await ScopeAsync();
        var (_, code) = await SeedAsync(scope);

        // When
        var data = await CheckAsync(code.Display, scope.PublicId, "customer");

        // Then
        Assert.False(data.GetProperty("valid").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenAnUnknownKind_WhenChecked_ThenNotValidRatherThanRefused()
    {
        // Given
        var (_, code) = await SeedAsync(null);

        // When
        var data = await CheckAsync(code.Display, null, "owner");

        // Then
        Assert.False(data.GetProperty("valid").GetBoolean());
    }
}
