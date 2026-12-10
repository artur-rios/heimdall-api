using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using static ArturRios.Heimdall.WebApi.Tests.Support.ApplicationSeeds;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for PUT /api/scopes/{scopeId}/applications/{id}/registration-invitations (UC-83, FR-AP-17): the
// wire name of the flag on the application, that any owner of the scope may set it, not only the application's own
// owner, the role gate, and the audit entry. The flows that need no database are unit-tested on the handler.
[Collection(nameof(FunctionalCollection))]
public class ApplicationControllerInvitationPermissionTests(PostgresFixture db)
    : WebApiTest<Program>(EnvironmentType.Local)
{
    private static string Route(Guid scopeId, Guid id) =>
        $"/api/scopes/{scopeId}/applications/{id}/registration-invitations";

    private Task<HttpResponseMessage> PutAsync(Guid scopeId, Guid id, object body) =>
        Gateway.Client.PutAsJsonAsync(Route(scopeId, id), body);

    private async Task<bool> StoredFlagAsync(Guid applicationId)
    {
        await using var context = db.CreateContext();
        return await context.Applications.AsNoTracking()
            .Where(x => x.PublicId == applicationId)
            .Select(x => x.CanSendRegistrationInvitations)
            .SingleAsync();
    }

    [FunctionalFact]
    public async Task GivenAnOwner_WhenEnabling_ThenGetShowsCanSendRegistrationInvitationsTrue()
    {
        // Given
        var (scope, owner, application) = await SeedOwnedApplicationAsync(db);
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin, null, scope.PublicId));

        // When
        var response = await PutAsync(scope.PublicId, application.PublicId, new { enabled = true });

        // Then the answer and the application both carry the flag under its wire name
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.True(answer.RootElement.GetProperty("data").GetProperty("canSendRegistrationInvitations").GetBoolean());
        }

        var read = await Gateway.Client.GetAsync($"/api/scopes/{scope.PublicId}/applications/{application.PublicId}");
        using var document = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.True(document.RootElement.GetProperty("data").GetProperty("canSendRegistrationInvitations").GetBoolean());
        Assert.True(await StoredFlagAsync(application.PublicId));
    }

    [FunctionalFact]
    public async Task GivenACoOwnerWhoDoesNotOwnTheApplication_WhenEnabling_ThenOk()
    {
        // Given a second owner of the scope, who does not own the application
        var (scope, _, application) = await SeedOwnedApplicationAsync(db);
        var coOwner = await Seeds.PersonAsync(
            db, Roles.ScopeAdmin, new PersonOptions { Name = "Co", EmailPrefix = "co", Owns = [scope] });
        Authorize(TestTokens.For(coOwner.PublicId, (int)Roles.ScopeAdmin, null, scope.PublicId));

        // When
        var response = await PutAsync(scope.PublicId, application.PublicId, new { enabled = true });

        // Then the consent is the scope's, so any of its owners gives it (FR-AP-17)
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await StoredFlagAsync(application.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAnOwnerOfAnotherScope_WhenEnabling_Then403()
    {
        // Given
        var (scope, _, application) = await SeedOwnedApplicationAsync(db);
        var (otherScope, stranger, _) = await SeedOwnedApplicationAsync(db);
        Authorize(TestTokens.For(stranger.PublicId, (int)Roles.ScopeAdmin, null, otherScope.PublicId));

        // When
        var response = await PutAsync(scope.PublicId, application.PublicId, new { enabled = true });

        // Then (AF-83c)
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(await StoredFlagAsync(application.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenEnabling_Then403()
    {
        // Given
        var (scope, _, application) = await SeedOwnedApplicationAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.User));

        // When
        var response = await PutAsync(scope.PublicId, application.PublicId, new { enabled = true });

        // Then the role gate refuses before the handler
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(await StoredFlagAsync(application.PublicId));
    }

    [FunctionalFact]
    public async Task GivenTheChange_WhenAudited_ThenOneEntryNamesTheApplication()
    {
        // Given
        var (scope, owner, application) = await SeedOwnedApplicationAsync(db);
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin, null, scope.PublicId));

        // When
        var response = await Gateway.PutAsync<DataOutput<SetApplicationInvitationPermissionCommandOutput?>>(
            Route(scope.PublicId, application.PublicId), new { enabled = true });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var context = db.CreateContext();
        var entry = await context.AuditLogs.AsNoTracking().SingleAsync(a =>
            a.Action == nameof(SetApplicationInvitationPermissionCommand) && a.TargetId == application.PublicId);
        Assert.True(entry.Succeeded);
        Assert.Equal(owner.PublicId, entry.ActorPersonId);
        Assert.Null(entry.ActorApplicationId);
    }
}
