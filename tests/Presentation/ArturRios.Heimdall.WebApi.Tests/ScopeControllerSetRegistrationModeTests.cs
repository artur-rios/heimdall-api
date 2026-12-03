using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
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

// Functional tests for PUT /api/scopes/{id}/registration-mode (UC-62, FR-RI-04): the mode by name on the
// wire, the actors the route admits, the Google sign-in conflict both ways against the real check
// constraint and conditional writes (FR-RI-03), and persistence. The order of checks is the handler's and
// is unit-tested there.
[Collection(nameof(FunctionalCollection))]
public class ScopeControllerSetRegistrationModeTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private static string Route(Guid scopeId) => $"/api/scopes/{scopeId}/registration-mode";

    private Task<HttpOutput<DataOutput<SetScopeRegistrationModeCommandOutput?>?>> SetAsync(Guid scopeId, string mode) =>
        Gateway.PutAsync<DataOutput<SetScopeRegistrationModeCommandOutput?>>(Route(scopeId), new { mode });

    private async Task<Scope> PersistedAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.AsNoTracking().FirstAsync(x => x.PublicId == scope.PublicId);
    }

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenModeSetByName_ThenOkAndTheResponseCarriesTheModeAndTheFlag()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.Client.PutAsJsonAsync(Route(scope.PublicId), new { mode = "OpenWithInvites" });

        // Then the wire carries the mode by name and the computed flag
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        Assert.Equal("OpenWithInvites", data.GetProperty("registrationMode").GetString());
        Assert.True(data.GetProperty("selfRegistrationEnabled").GetBoolean());
        Assert.Equal(
            ScopeMessages.RegistrationModeUpdatedSuccessfully,
            document.RootElement.GetProperty("messages")[0].GetString());
        Assert.Equal(RegistrationModes.OpenWithInvites, (await PersistedAsync(scope)).RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenModeSetToInviteOnly_ThenSelfRegistrationIsReportedClosed()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SetAsync(scope.PublicId, "InviteOnly");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RegistrationModes.InviteOnly, response.Body!.Data!.RegistrationMode);
        Assert.False(response.Body.Data.SelfRegistrationEnabled);
        Assert.Equal(RegistrationModes.InviteOnly, (await PersistedAsync(scope)).RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenAnOwningScopeAdmin_WhenModeSet_ThenOk()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "owner", Owns = [scope] });
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await SetAsync(scope.PublicId, "InviteOnly");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([owner.PublicId], response.Body!.Data!.OwnerIds);
        Assert.Equal(RegistrationModes.InviteOnly, (await PersistedAsync(scope)).RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdminOfAnotherScope_WhenModeSet_ThenForbiddenAndModeUnchanged()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        var other = await Seeds.ScopeAsync(db);
        var stranger = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "stranger", Owns = [other] });
        Authorize(TestTokens.For(stranger.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await SetAsync(scope.PublicId, "OpenWithoutInvites");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(ScopeMessages.NotScopeOwner, response.Body!.Errors);
        Assert.Equal(RegistrationModes.Closed, (await PersistedAsync(scope)).RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenModeSet_ThenForbiddenAndModeUnchanged()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.User));

        // When
        var response = await SetAsync(scope.PublicId, "OpenWithoutInvites");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(RegistrationModes.Closed, (await PersistedAsync(scope)).RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenGoogleOn_WhenModeSetToClosed_ThenConflictAndNeitherSettingMoves()
    {
        // Given an open scope with Google sign-in on
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions
        {
            RegistrationMode = RegistrationModes.OpenWithInvites,
            GoogleSignInEnabled = true
        });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SetAsync(scope.PublicId, "Closed");

        // Then (AF-62d)
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(ScopeMessages.CloseRequiresGoogleSignInOff, response.Body!.Errors);
        var persisted = await PersistedAsync(scope);
        Assert.Equal(RegistrationModes.OpenWithInvites, persisted.RegistrationMode);
        Assert.True(persisted.GoogleSignInEnabled);
    }

    [FunctionalFact]
    public async Task GivenAClosedScope_WhenGoogleEnabled_ThenConflictAndNeitherSettingMoves()
    {
        // Given a Closed scope, Google sign-in off
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When Google sign-in is turned on (UC-24, FR-RI-03)
        var response = await Gateway.PutAsync<DataOutput<SetGoogleSignInCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/google-signin", new { enabled = true });

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(ScopeMessages.GoogleSignInRequiresOpenRegistration, response.Body!.Errors);
        var persisted = await PersistedAsync(scope);
        Assert.False(persisted.GoogleSignInEnabled);
        Assert.Equal(RegistrationModes.Closed, persisted.RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenNoMode_WhenPut_ThenBadRequestAndModeUnchanged()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.PutAsync<DataOutput<SetScopeRegistrationModeCommandOutput?>>(Route(scope.PublicId), new { });

        // Then (AF-62a)
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(ScopeMessages.RegistrationModeRequired, response.Body!.Errors);
        Assert.Equal(RegistrationModes.Closed, (await PersistedAsync(scope)).RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenANameThatIsNoMode_WhenPut_ThenBadRequestAndModeUnchanged()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SetAsync(scope.PublicId, "Sometimes");

        // Then (AF-62a: a value that cannot be read as a mode is a malformed request)
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(RequestMessages.Malformed, response.Body!.Errors);
        Assert.Equal(RegistrationModes.Closed, (await PersistedAsync(scope)).RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownScope_WhenModeSet_ThenNotFound()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SetAsync(Guid.NewGuid(), "InviteOnly");

        // Then (AF-62b)
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(ScopeMessages.ScopeNotFound, response.Body!.Errors);
    }
}
