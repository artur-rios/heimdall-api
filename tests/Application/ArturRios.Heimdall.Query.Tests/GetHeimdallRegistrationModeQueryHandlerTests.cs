using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Handlers;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;

namespace ArturRios.Heimdall.Query.Tests;

// Unit tests for GetHeimdallRegistrationModeQueryHandler (UC-63 step 1, FR-RI-06): the single
// SYSTEM_SETTINGS row answers with its mode and when it was set.
public class GetHeimdallRegistrationModeQueryHandlerTests
{
    [UnitTheory]
    [InlineData(RegistrationModes.InviteOnly)]
    [InlineData(RegistrationModes.Closed)]
    public async Task GivenHeimdallsSettings_WhenRead_ThenTheModeAndItsTimeAreAnswered(RegistrationModes mode)
    {
        // Given
        var updatedAt = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        var settings = new AsyncFakeRepository<SystemSettings, long>();
        await settings.CreateAsync(new SystemSettings { RegistrationMode = mode, UpdatedAt = updatedAt });

        // When
        var output = await new GetHeimdallRegistrationModeQueryHandler(settings)
            .HandleAsync(new GetHeimdallRegistrationModeQuery());

        // Then
        Assert.True(output.Success);
        Assert.Equal(mode, output.Data!.Mode);
        Assert.Equal(updatedAt, output.Data.UpdatedAt);
    }
}
