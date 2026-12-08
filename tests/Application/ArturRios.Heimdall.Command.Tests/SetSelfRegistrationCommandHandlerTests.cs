using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for SetSelfRegistrationCommandHandler (UC-47 toggle, FR-SR-02): the same rules as UC-24's
// Google toggle — the value must be stated, the scope must be live, a Scope Admin must own it.
public class SetSelfRegistrationCommandHandlerTests
{
    private static IScopeOwnershipChecker OwnershipChecker(bool allowed = true)
    {
        var checker = new Mock<IScopeOwnershipChecker>();
        checker
            .Setup(c => c.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<ScopeIntents>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(allowed ? ScopeAccess.Allowed : ScopeAccess.Denied);
        return checker.Object;
    }

    private static async Task<(AsyncFakeRepository<Scope, long> scopes, Scope scope)> ScopeStoreAsync(
        bool isDeleted = false, bool selfRegistrationEnabled = false, RegistrationModes? mode = null,
        bool googleSignInEnabled = false)
    {
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Acme",
            IsDeleted = isDeleted,
            RegistrationMode = mode ??
                               (selfRegistrationEnabled ? RegistrationModes.OpenWithoutInvites : RegistrationModes.Closed),
            GoogleSignInEnabled = googleSignInEnabled
        };
        await scopes.CreateAsync(scope);
        return (scopes, scope);
    }

    private static SetSelfRegistrationCommandHandler Handler(
        AsyncFakeRepository<Scope, long> scopes, bool ownershipAllowed = true) =>
        new(new SetSelfRegistrationCommandValidator(), scopes, InMemoryAtomicWrites.Instance,
            OwnershipChecker(ownershipAllowed));

    private static SetSelfRegistrationCommand Command(Guid scopeId, bool? enabled) => new()
    {
        Id = scopeId,
        Enabled = enabled,
        ActingRole = (int)Roles.SystemAdmin,
        ActingPersonId = Guid.NewGuid()
    };

    [UnitFact]
    public async Task GivenAClosedScope_WhenEnabling_ThenFlagIsOnAndReturned()
    {
        var (scopes, scope) = await ScopeStoreAsync();

        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, enabled: true));

        Assert.True(output.Success);
        Assert.Contains(ScopeMessages.SelfRegistrationUpdatedSuccessfully, output.Messages);
        Assert.True(output.Data!.SelfRegistrationEnabled);
        Assert.True(scopes.Query().Single().RegistrationMode.OpensSelfRegistration());
    }

    [UnitFact]
    public async Task GivenAnOwningScopeAdmin_WhenEnabling_ThenFlagIsOn()
    {
        var (scopes, scope) = await ScopeStoreAsync();
        var command = Command(scope.PublicId, enabled: true);
        command.ActingRole = (int)Roles.ScopeAdmin;

        var output = await Handler(scopes, ownershipAllowed: true).HandleAsync(command);

        Assert.True(output.Success);
        Assert.True(scopes.Query().Single().RegistrationMode.OpensSelfRegistration());
    }

    [UnitFact]
    public async Task GivenAnOpenScope_WhenDisabling_ThenFlagIsOff()
    {
        var (scopes, scope) = await ScopeStoreAsync(selfRegistrationEnabled: true);

        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, enabled: false));

        Assert.True(output.Success);
        Assert.False(scopes.Query().Single().RegistrationMode.OpensSelfRegistration());
    }

    [UnitFact]
    public async Task GivenNoEnabledValue_WhenHandling_ThenEnabledRequiredAndFlagUnchanged()
    {
        var (scopes, scope) = await ScopeStoreAsync(selfRegistrationEnabled: true);

        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, enabled: null));

        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.EnabledRequired, output.Errors);
        Assert.True(scopes.Query().Single().RegistrationMode.OpensSelfRegistration());
    }

    [UnitFact]
    public async Task GivenADeletedScope_WhenHandling_ThenScopeNotFound()
    {
        var (scopes, scope) = await ScopeStoreAsync(isDeleted: true);

        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, enabled: true));

        Assert.Contains(ScopeMessages.ScopeNotFound, output.Errors);
        Assert.False(scopes.Query().Single().RegistrationMode.OpensSelfRegistration());
    }

    [UnitFact]
    public async Task GivenAScopeAdminWhoDoesNotOwnTheScope_WhenHandling_ThenNotScopeOwnerAndFlagUnchanged()
    {
        var (scopes, scope) = await ScopeStoreAsync();

        var output = await Handler(scopes, ownershipAllowed: false)
            .HandleAsync(Command(scope.PublicId, enabled: true));

        Assert.Contains(ScopeMessages.NotScopeOwner, output.Errors);
        Assert.False(scopes.Query().Single().RegistrationMode.OpensSelfRegistration());
    }

    [UnitFact]
    public async Task GivenSelfRegistrationTrue_WhenPut_ThenModeIsOpenWithoutInvites()
    {
        // Given an invite-only scope (FR-SR-02: true stands for OpenWithoutInvites)
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, enabled: true));

        // Then
        Assert.True(output.Success);
        Assert.Equal(RegistrationModes.OpenWithoutInvites, output.Data!.RegistrationMode);
        Assert.True(output.Data.SelfRegistrationEnabled);
        Assert.Equal(RegistrationModes.OpenWithoutInvites, scopes.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenSelfRegistrationFalse_WhenPut_ThenModeIsClosed()
    {
        // Given an open scope that also accepts invitations
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.OpenWithInvites);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, enabled: false));

        // Then false stands for Closed, not for InviteOnly
        Assert.Equal(RegistrationModes.Closed, output.Data!.RegistrationMode);
        Assert.Equal(RegistrationModes.Closed, scopes.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenGoogleOn_WhenSelfRegistrationFalse_ThenConflictAndModeUnchanged()
    {
        // Given an open scope with Google sign-in on (FR-RI-03 under FR-SR-02's mapping)
        var (scopes, scope) = await ScopeStoreAsync(selfRegistrationEnabled: true, googleSignInEnabled: true);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, enabled: false));

        // Then
        Assert.Equal([ScopeMessages.CloseRequiresGoogleSignInOff], output.Errors);
        var stored = scopes.Query().Single();
        Assert.Equal(RegistrationModes.OpenWithoutInvites, stored.RegistrationMode);
        Assert.True(stored.GoogleSignInEnabled);
    }
}
