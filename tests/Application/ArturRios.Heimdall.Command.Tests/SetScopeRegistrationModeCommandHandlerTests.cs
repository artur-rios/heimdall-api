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

// Unit tests for SetScopeRegistrationModeCommandHandler (UC-62, FR-RI-04): the mode is stated and names
// one of the four (AF-62a), the scope is live (AF-62b), a Scope Admin owns it (AF-62c), and a scope whose
// Google sign-in is on cannot be closed (AF-62d, FR-RI-03), even when Google was turned on after the read.
public class SetScopeRegistrationModeCommandHandlerTests
{
    private static readonly DateTime s_seededUpdatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static IScopeOwnershipChecker OwnershipChecker(bool allowed = true)
    {
        var checker = new Mock<IScopeOwnershipChecker>();
        checker
            .Setup(c => c.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<ScopeIntents>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(allowed ? ScopeAccess.Allowed : ScopeAccess.Denied);
        return checker.Object;
    }

    private static async Task<(AsyncFakeRepository<Scope, long> scopes, Scope scope)> ScopeStoreAsync(
        RegistrationModes mode = RegistrationModes.Closed, bool googleSignInEnabled = false, bool isDeleted = false)
    {
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Acme",
            Description = "Acme tenant",
            RegistrationMode = mode,
            GoogleSignInEnabled = googleSignInEnabled,
            RegistrationInvitationUrl = "https://acme.test/join",
            IsDeleted = isDeleted,
            CreatedAt = s_seededUpdatedAt,
            UpdatedAt = s_seededUpdatedAt
        };
        await scopes.CreateAsync(scope);
        return (scopes, scope);
    }

    private static SetScopeRegistrationModeCommandHandler Handler(
        AsyncFakeRepository<Scope, long> scopes, bool ownershipAllowed = true, InMemoryAtomicWrites? atomicWrites = null) =>
        new(new SetScopeRegistrationModeCommandValidator(), scopes, atomicWrites ?? InMemoryAtomicWrites.Instance,
            OwnershipChecker(ownershipAllowed));

    private static SetScopeRegistrationModeCommand Command(
        Guid scopeId, RegistrationModes? mode, Roles actingRole = Roles.SystemAdmin) => new()
        {
            Id = scopeId,
            Mode = mode,
            ActingRole = (int)actingRole,
            ActingPersonId = Guid.NewGuid()
        };

    [UnitTheory]
    [InlineData(RegistrationModes.OpenWithoutInvites, true)]
    [InlineData(RegistrationModes.OpenWithInvites, true)]
    [InlineData(RegistrationModes.InviteOnly, false)]
    public async Task GivenAClosedScope_WhenModeSet_ThenStoredAndReturnedWithTheComputedFlag(
        RegistrationModes mode, bool opensSelfRegistration)
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, mode));

        // Then
        Assert.True(output.Success);
        Assert.Contains(ScopeMessages.RegistrationModeUpdatedSuccessfully, output.Messages);
        Assert.Equal(mode, output.Data!.RegistrationMode);
        Assert.Equal(opensSelfRegistration, output.Data.SelfRegistrationEnabled);
        Assert.Equal(scope.PublicId, output.Data.Id);
        Assert.Equal("https://acme.test/join", output.Data.RegistrationInvitationUrl);
        Assert.Equal(mode, scopes.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenAnOpenScope_WhenModeSet_ThenUpdatedAtIsStampedAndNothingElseMoves()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(RegistrationModes.OpenWithoutInvites, googleSignInEnabled: true);

        // When
        await Handler(scopes).HandleAsync(Command(scope.PublicId, RegistrationModes.InviteOnly));

        // Then
        var stored = scopes.Query().Single();
        Assert.True(stored.UpdatedAt > s_seededUpdatedAt);
        Assert.Equal("Acme", stored.Name);
        Assert.Equal("Acme tenant", stored.Description);
        Assert.True(stored.GoogleSignInEnabled);
        Assert.Equal("https://acme.test/join", stored.RegistrationInvitationUrl);
    }

    [UnitFact]
    public async Task GivenAnOwningScopeAdmin_WhenModeSet_ThenStored()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();

        // When
        var output = await Handler(scopes, ownershipAllowed: true)
            .HandleAsync(Command(scope.PublicId, RegistrationModes.InviteOnly, Roles.ScopeAdmin));

        // Then
        Assert.True(output.Success);
        Assert.Equal(RegistrationModes.InviteOnly, scopes.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenNoMode_WhenHandled_ThenRegistrationModeRequiredAndModeUnchanged()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(RegistrationModes.InviteOnly);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, null));

        // Then
        Assert.False(output.Success);
        Assert.Equal([ScopeMessages.RegistrationModeRequired], output.Errors);
        Assert.Equal(RegistrationModes.InviteOnly, scopes.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenANumberThatNamesNoMode_WhenHandled_ThenRegistrationModeRequiredAndModeUnchanged()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(RegistrationModes.InviteOnly);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, (RegistrationModes)9));

        // Then
        Assert.Equal([ScopeMessages.RegistrationModeRequired], output.Errors);
        Assert.Equal(RegistrationModes.InviteOnly, scopes.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenAnUnknownScope_WhenModeSet_ThenScopeNotFound()
    {
        // Given
        var (scopes, _) = await ScopeStoreAsync();

        // When
        var output = await Handler(scopes).HandleAsync(Command(Guid.NewGuid(), RegistrationModes.InviteOnly));

        // Then
        Assert.Equal([ScopeMessages.ScopeNotFound], output.Errors);
    }

    [UnitFact]
    public async Task GivenADeletedScope_WhenModeSet_ThenScopeNotFoundAndModeUnchanged()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(isDeleted: true);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, RegistrationModes.InviteOnly));

        // Then
        Assert.Equal([ScopeMessages.ScopeNotFound], output.Errors);
        Assert.Equal(RegistrationModes.Closed, scopes.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenAScopeAdminWhoDoesNotOwnTheScope_WhenModeSet_ThenNotScopeOwnerAndModeUnchanged()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();

        // When
        var output = await Handler(scopes, ownershipAllowed: false)
            .HandleAsync(Command(scope.PublicId, RegistrationModes.InviteOnly, Roles.ScopeAdmin));

        // Then
        Assert.Equal([ScopeMessages.NotScopeOwner], output.Errors);
        Assert.Equal(RegistrationModes.Closed, scopes.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenGoogleOn_WhenModeSetToClosed_ThenConflictAndModeUnchanged()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(RegistrationModes.InviteOnly, googleSignInEnabled: true);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, RegistrationModes.Closed));

        // Then
        Assert.Equal([ScopeMessages.CloseRequiresGoogleSignInOff], output.Errors);
        var stored = scopes.Query().Single();
        Assert.Equal(RegistrationModes.InviteOnly, stored.RegistrationMode);
        Assert.True(stored.GoogleSignInEnabled);
    }

    [UnitFact]
    public async Task GivenGoogleTurnedOnAfterTheRead_WhenModeSetToClosed_ThenConflictAndModeUnchanged()
    {
        // Given Google sign-in switched on between the handler's read and its write
        var (scopes, scope) = await ScopeStoreAsync(RegistrationModes.InviteOnly);
        var atomicWrites = new InMemoryAtomicWrites { BeforeScopeWrite = s => s.GoogleSignInEnabled = true };

        // When
        var output = await Handler(scopes, atomicWrites: atomicWrites)
            .HandleAsync(Command(scope.PublicId, RegistrationModes.Closed));

        // Then
        Assert.Equal([ScopeMessages.CloseRequiresGoogleSignInOff], output.Errors);
        Assert.Equal(RegistrationModes.InviteOnly, scopes.Query().Single().RegistrationMode);
    }

    [UnitFact]
    public async Task GivenTheScopeDeletedAfterTheRead_WhenModeSetToClosed_ThenScopeNotFound()
    {
        // Given the scope deleted between the handler's read and its write, with Google sign-in on
        var (scopes, scope) = await ScopeStoreAsync(RegistrationModes.InviteOnly, googleSignInEnabled: true);
        var atomicWrites = new InMemoryAtomicWrites { BeforeScopeWrite = s => s.IsDeleted = true };

        // When
        var output = await Handler(scopes, atomicWrites: atomicWrites)
            .HandleAsync(Command(scope.PublicId, RegistrationModes.Closed));

        // Then the deletion is the answer, not the Google conflict
        Assert.Equal([ScopeMessages.ScopeNotFound], output.Errors);
    }

    [UnitFact]
    public async Task GivenGoogleOff_WhenModeSetToClosed_ThenClosed()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(RegistrationModes.OpenWithInvites);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, RegistrationModes.Closed));

        // Then
        Assert.True(output.Success);
        Assert.False(output.Data!.SelfRegistrationEnabled);
        Assert.Equal(RegistrationModes.Closed, scopes.Query().Single().RegistrationMode);
    }
}
