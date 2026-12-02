using System.Net;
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

// Functional tests for PUT /api/scopes/{id}/self-registration (UC-47 toggle, FR-SR-02). The rules are
// the handler's and are unit-tested there; these pin the route, the role requirement and persistence.
[Collection(nameof(FunctionalCollection))]
public class ScopeControllerSetSelfRegistrationTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private static string Route(Guid scopeId) => $"/api/scopes/{scopeId}/self-registration";

    private Task<HttpOutput<DataOutput<SetSelfRegistrationCommandOutput?>?>> SetAsync(Guid scopeId, bool enabled) =>
        Gateway.PutAsync<DataOutput<SetSelfRegistrationCommandOutput?>>(Route(scopeId), new { enabled });

    private async Task<bool> PersistedFlagAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        var persisted = await context.Scopes.AsNoTracking().FirstAsync(x => x.PublicId == scope.PublicId);
        return persisted.RegistrationMode.OpensSelfRegistration();
    }

    [FunctionalFact]
    public async Task GivenANewScope_WhenReadingItsFlag_ThenSelfRegistrationIsClosed()
    {
        var scope = await Seeds.ScopeAsync(db);

        Assert.False(await PersistedFlagAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenPutSelfRegistrationEnabled_ThenOkAndFlagIsOn()
    {
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        var response = await SetAsync(scope.PublicId, enabled: true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body!.Data!.SelfRegistrationEnabled);
        Assert.Contains(ScopeMessages.SelfRegistrationUpdatedSuccessfully, response.Body.Messages);
        Assert.True(await PersistedFlagAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenPutSelfRegistration_ThenForbiddenAndFlagUnchanged()
    {
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.User));

        var response = await SetAsync(scope.PublicId, enabled: true);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(await PersistedFlagAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenGoogleOn_WhenPutSelfRegistrationDisabled_ThenConflictAndNeitherSettingMoves()
    {
        // Given an open scope with Google sign-in on (FR-RI-03 under FR-SR-02's mapping)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions
        {
            RegistrationMode = RegistrationModes.OpenWithoutInvites,
            GoogleSignInEnabled = true
        });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SetAsync(scope.PublicId, enabled: false);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(ScopeMessages.CloseRequiresGoogleSignInOff, response.Body!.Errors);
        await using var context = db.CreateContext();
        var persisted = await context.Scopes.AsNoTracking().FirstAsync(x => x.PublicId == scope.PublicId);
        Assert.Equal(RegistrationModes.OpenWithoutInvites, persisted.RegistrationMode);
        Assert.True(persisted.GoogleSignInEnabled);
    }

    [FunctionalFact]
    public async Task GivenAnInviteOnlyScope_WhenPutSelfRegistrationEnabled_ThenOpenWithoutInvites()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SetAsync(scope.PublicId, enabled: true);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RegistrationModes.OpenWithoutInvites, response.Body!.Data!.RegistrationMode);
        await using var context = db.CreateContext();
        var persisted = await context.Scopes.AsNoTracking().FirstAsync(x => x.PublicId == scope.PublicId);
        Assert.Equal(RegistrationModes.OpenWithoutInvites, persisted.RegistrationMode);
    }
}
