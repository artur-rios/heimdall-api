using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for GET and PUT /api/system/registration-mode (UC-63, FR-RI-06): System Admins only, the
// mode by name on the wire, Closed and InviteOnly and nothing else, and the single SYSTEM_SETTINGS row.
// The row is shared by every test of the suite, so a test that changes it puts InviteOnly — the
// migration's value — back before it ends.
[Collection(nameof(FunctionalCollection))]
public class SystemControllerRegistrationModeTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Route = "/api/system/registration-mode";

    private Task<HttpOutput<DataOutput<SetHeimdallRegistrationModeCommandOutput?>?>> SetAsync(string mode) =>
        Gateway.PutAsync<DataOutput<SetHeimdallRegistrationModeCommandOutput?>>(Route, new { mode });

    private async Task<SystemSettings> PersistedAsync()
    {
        await using var context = db.CreateContext();
        return await context.SystemSettings.AsNoTracking().SingleAsync();
    }

    private async Task RestoreInviteOnlyAsync()
    {
        await using var context = db.CreateContext();
        await context.SystemSettings.ExecuteUpdateAsync(set => set
            .SetProperty(x => x.RegistrationMode, RegistrationModes.InviteOnly));
    }

    [FunctionalFact]
    public async Task GivenAFreshDatabase_WhenASystemAdminReadsTheMode_ThenInviteOnlyByNameWithItsTime()
    {
        // Given the row the migration writes
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.Client.GetAsync(Route);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        Assert.Equal("InviteOnly", data.GetProperty("mode").GetString());
        Assert.Equal((await PersistedAsync()).UpdatedAt, data.GetProperty("updatedAt").GetDateTime(), TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenInviteOnly_WhenClosedIsPutThenRead_ThenClosed()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var before = await PersistedAsync();

        try
        {
            // When
            var put = await SetAsync("Closed");
            var get = await Gateway.GetAsync<DataOutput<HeimdallRegistrationModeOutput?>>(Route);

            // Then
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Contains(RegistrationInvitationMessages.HeimdallRegistrationModeUpdated, put.Body!.Messages);
            Assert.Equal(RegistrationModes.Closed, put.Body.Data!.Mode);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            Assert.Equal(RegistrationModes.Closed, get.Body!.Data!.Mode);
            Assert.Equal(put.Body.Data.UpdatedAt, get.Body.Data.UpdatedAt, TimeSpan.FromMilliseconds(1));

            var persisted = await PersistedAsync();
            Assert.Equal(RegistrationModes.Closed, persisted.RegistrationMode);
            Assert.True(persisted.UpdatedAt > before.UpdatedAt);
        }
        finally
        {
            await RestoreInviteOnlyAsync();
        }
    }

    [FunctionalFact]
    public async Task GivenClosed_WhenInviteOnlyIsPut_ThenInviteOnly()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        try
        {
            await SetAsync("Closed");

            // When
            var response = await SetAsync("InviteOnly");

            // Then
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(RegistrationModes.InviteOnly, (await PersistedAsync()).RegistrationMode);
        }
        finally
        {
            await RestoreInviteOnlyAsync();
        }
    }

    [FunctionalTheory]
    [InlineData("OpenWithInvites")]
    [InlineData("OpenWithoutInvites")]
    public async Task GivenASystemAdmin_WhenAnOpenModeIsPut_ThenBadRequestAndModeUnchanged(string mode)
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await SetAsync(mode);

        // Then (AF-63b)
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(RegistrationInvitationMessages.HeimdallModeNotAllowed, response.Body!.Errors);
        Assert.Equal(RegistrationModes.InviteOnly, (await PersistedAsync()).RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenNoMode_WhenPut_ThenBadRequest()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.Client.PutAsJsonAsync(Route, new { });

        // Then (AF-63a)
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(ScopeMessages.RegistrationModeRequired, await response.Content.ReadAsStringAsync());
    }

    [FunctionalFact]
    public async Task GivenAScopeAdmin_WhenTheModeIsReadOrSet_ThenForbiddenAndModeUnchanged()
    {
        // Given (AF-63c)
        Authorize(TestTokens.ForRole((int)Roles.ScopeAdmin));

        // When
        var get = await Gateway.Client.GetAsync(Route);
        var put = await SetAsync("Closed");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.Equal(RegistrationModes.InviteOnly, (await PersistedAsync()).RegistrationMode);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenTheModeIsRead_ThenUnauthorized()
    {
        // Given / When
        var response = await Gateway.Client.GetAsync(Route);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
