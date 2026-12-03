using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for SetHeimdallRegistrationModeCommandHandler (UC-63, FR-RI-06): Heimdall's own mode is
// Closed or InviteOnly and nothing else (AF-63b), a mode must be stated (AF-63a), and a change writes the
// single SYSTEM_SETTINGS row and answers the mode with when it was set. The System Admin requirement
// (AF-63c) is the controller's attribute, covered by SystemControllerRegistrationModeTests.
public class SetHeimdallRegistrationModeCommandHandlerTests
{
    private static readonly DateTime s_seededUpdatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static async Task<AsyncFakeRepository<SystemSettings, long>> SettingsAsync(
        RegistrationModes mode = RegistrationModes.InviteOnly)
    {
        // The fake numbers rows from 1, which is the singleton's id.
        var settings = new AsyncFakeRepository<SystemSettings, long>();
        await settings.CreateAsync(new SystemSettings { RegistrationMode = mode, UpdatedAt = s_seededUpdatedAt });
        return settings;
    }

    private static SetHeimdallRegistrationModeCommandHandler Handler(AsyncFakeRepository<SystemSettings, long> settings) =>
        new(new SetHeimdallRegistrationModeCommandValidator(), settings, settings);

    private static SetHeimdallRegistrationModeCommand Command(RegistrationModes? mode) => new() { Mode = mode };

    [UnitTheory]
    [InlineData(RegistrationModes.InviteOnly, RegistrationModes.Closed)]
    [InlineData(RegistrationModes.Closed, RegistrationModes.InviteOnly)]
    public async Task GivenHeimdallsMode_WhenAnotherAllowedModeIsSet_ThenStoredAndReturnedWithItsTime(
        RegistrationModes current, RegistrationModes requested)
    {
        // Given
        var settings = await SettingsAsync(current);

        // When
        var output = await Handler(settings).HandleAsync(Command(requested));

        // Then
        Assert.True(output.Success);
        Assert.Contains(RegistrationInvitationMessages.HeimdallRegistrationModeUpdated, output.Messages);
        Assert.Equal(requested, output.Data!.Mode);
        var stored = settings.Query().Single();
        Assert.Equal(SystemSettings.SingletonId, stored.Id);
        Assert.Equal(requested, stored.RegistrationMode);
        Assert.True(stored.UpdatedAt > s_seededUpdatedAt);
        Assert.Equal(stored.UpdatedAt, output.Data.UpdatedAt);
    }

    [UnitFact]
    public async Task GivenNoMode_WhenHandled_ThenRegistrationModeRequiredAndModeUnchanged()
    {
        // Given
        var settings = await SettingsAsync();

        // When
        var output = await Handler(settings).HandleAsync(Command(null));

        // Then
        Assert.Equal([ScopeMessages.RegistrationModeRequired], output.Errors);
        Assert.Equal(RegistrationModes.InviteOnly, settings.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenANumberThatNamesNoMode_WhenHandled_ThenRegistrationModeRequired()
    {
        // Given
        var settings = await SettingsAsync();

        // When
        var output = await Handler(settings).HandleAsync(Command((RegistrationModes)7));

        // Then
        Assert.Equal([ScopeMessages.RegistrationModeRequired], output.Errors);
    }

    [UnitTheory]
    [InlineData(RegistrationModes.OpenWithInvites)]
    [InlineData(RegistrationModes.OpenWithoutInvites)]
    public async Task GivenHeimdall_WhenModeSetToOpenWithInvites_ThenBadRequest(RegistrationModes open)
    {
        // Given
        var settings = await SettingsAsync();

        // When
        var output = await Handler(settings).HandleAsync(Command(open));

        // Then
        Assert.False(output.Success);
        Assert.Equal([RegistrationInvitationMessages.HeimdallModeNotAllowed], output.Errors);
        var stored = settings.Query().Single();
        Assert.Equal(RegistrationModes.InviteOnly, stored.RegistrationMode);
        Assert.Equal(s_seededUpdatedAt, stored.UpdatedAt);
    }
}
