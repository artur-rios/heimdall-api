using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using FluentValidation;
using FluentValidation.Results;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for SetGoogleSignInCommandHandler (UC-24): the main flow writing the flag in both
// directions and for both actors, AF-24a (scope missing or logically deleted), AF-24b delegation (the
// checker rejects the actor), and AF-24c (an omitted `enabled`, which must not silently disable the
// setting). The AF-24b ownership rule itself is covered by ScopeOwnershipCheckerTests;
// the 401/403-by-attribute flows are covered by ScopeControllerSetGoogleSignInTests.
public class SetGoogleSignInCommandHandlerTests
{
    private static readonly DateTime s_seededUpdatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Mock<IValidator<SetGoogleSignInCommand>> ValidValidator()
    {
        var validator = new Mock<IValidator<SetGoogleSignInCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<SetGoogleSignInCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());
        return validator;
    }

    private static IScopeOwnershipChecker OwnershipChecker(bool allowed = true)
    {
        var checker = new Mock<IScopeOwnershipChecker>();
        checker
            .Setup(c => c.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<ScopeIntents>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(allowed ? ScopeAccess.Allowed : ScopeAccess.Denied);
        return checker.Object;
    }

    private static async Task<Scope> SeedScopeAsync(
        AsyncFakeRepository<Scope, long> scopes,
        bool googleSignInEnabled = false,
        bool isDeleted = false,
        Guid? ownerPublicId = null,
        RegistrationModes registrationMode = RegistrationModes.InviteOnly)
    {
        // Bogus builds the owner person; only the field the projection reads is pinned.
        var owner = new Bogus.Faker<Person>()
            .RuleFor(p => p.PublicId, _ => ownerPublicId ?? Guid.NewGuid())
            .Generate();

        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = $"scope-{Guid.NewGuid():N}",
            Description = "A scope",
            GoogleSignInEnabled = googleSignInEnabled,
            // Google sign-in needs a mode other than Closed (FR-RI-03); the migration gives such scopes InviteOnly
            RegistrationMode = registrationMode,
            RegistrationInvitationUrl = "https://scope.test/join",
            IsDeleted = isDeleted,
            CreatedAt = s_seededUpdatedAt,
            UpdatedAt = s_seededUpdatedAt,
            Owners = [new ScopeOwner { Person = owner }]
        };

        await scopes.CreateAsync(scope);

        return scope;
    }

    private static SetGoogleSignInCommand Command(
        Guid scopeId, bool? enabled = true, Roles actingRole = Roles.SystemAdmin, Guid? actingPersonId = null) =>
        new()
        {
            Id = scopeId,
            Enabled = enabled,
            ActingRole = (int)actingRole,
            ActingPersonId = actingPersonId ?? Guid.NewGuid()
        };

    private static SetGoogleSignInCommandHandler Handler(
        AsyncFakeRepository<Scope, long> scopes,
        bool allowed = true,
        Mock<IValidator<SetGoogleSignInCommand>>? validator = null) =>
        new((validator ?? ValidValidator()).Object, scopes, InMemoryAtomicWrites.Instance, OwnershipChecker(allowed));

    private static async Task<Scope> StoredAsync(AsyncFakeRepository<Scope, long> scopes, Scope scope) =>
        (await scopes.GetAllAsync()).Data!.Single(x => x.PublicId == scope.PublicId);

    [UnitFact]
    public async Task GivenSystemAdminAndEnabledTrue_WhenHandlingSetGoogleSignIn_ThenFlagIsEnabled()
    {
        // Given a scope with Google Sign-In off (UC-24 main flow, FR-GO-01)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var handler = Handler(scopes);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, enabled: true));

        // Then — output
        Assert.True(output.Success);
        Assert.True(output.Data!.GoogleSignInEnabled);
        Assert.Contains(ScopeMessages.GoogleSignInUpdatedSuccessfully, output.Messages);

        // Then — persisted state
        Assert.True((await StoredAsync(scopes, scope)).GoogleSignInEnabled);
    }

    [UnitFact]
    public async Task GivenSystemAdminAndEnabledFalse_WhenHandlingSetGoogleSignIn_ThenFlagIsDisabled()
    {
        // Given a scope with Google Sign-In already on — the "Disable" half of UC-24
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, googleSignInEnabled: true);
        var handler = Handler(scopes);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, enabled: false));

        // Then
        Assert.True(output.Success);
        Assert.False(output.Data!.GoogleSignInEnabled);
        Assert.False((await StoredAsync(scopes, scope)).GoogleSignInEnabled);
    }

    [UnitFact]
    public async Task GivenExistingOwnerActor_WhenHandlingSetGoogleSignIn_ThenFlagIsUpdated()
    {
        // Given a Scope Admin actor the checker accepts as an owner of the scope (FR-GO-02)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var handler = Handler(scopes);

        // When
        var output = await handler.HandleAsync(
            Command(scope.PublicId, enabled: true, Roles.ScopeAdmin, Guid.NewGuid()));

        // Then
        Assert.True(output.Success);
        Assert.Contains(ScopeMessages.GoogleSignInUpdatedSuccessfully, output.Messages);
        Assert.True((await StoredAsync(scopes, scope)).GoogleSignInEnabled);
    }

    [UnitFact]
    public async Task GivenScope_WhenHandlingSetGoogleSignIn_ThenUpdatedAtIsStamped()
    {
        // Given a scope whose UpdatedAt is in the past (no DB trigger maintains it)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var handler = Handler(scopes);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.UpdatedAt > s_seededUpdatedAt);
        Assert.Equal(s_seededUpdatedAt, output.Data.CreatedAt);
        Assert.True((await StoredAsync(scopes, scope)).UpdatedAt > s_seededUpdatedAt);
    }

    [UnitFact]
    public async Task GivenOutput_WhenHandlingSetGoogleSignIn_ThenItCarriesTheScopeWithPublicIdentifiersOnly()
    {
        // Given a scope with a known owner (UC-24 step 6 returns the scope, SRD §4.0 / NFR-15)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var ownerPublicId = Guid.NewGuid();
        var scope = await SeedScopeAsync(scopes, ownerPublicId: ownerPublicId);
        var handler = Handler(scopes);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.Equal(scope.PublicId, output.Data!.Id);
        Assert.Equal(scope.Name, output.Data.Name);
        Assert.Equal("A scope", output.Data.Description);
        Assert.Equal([ownerPublicId], output.Data.OwnerIds);
        Assert.Equal(RegistrationModes.InviteOnly, output.Data.RegistrationMode);
        Assert.False(output.Data.SelfRegistrationEnabled);
        Assert.Equal("https://scope.test/join", output.Data.RegistrationInvitationUrl);
    }

    [UnitFact]
    public async Task GivenAnOpenScope_WhenHandlingSetGoogleSignIn_ThenTheOutputReportsSelfRegistrationOpen()
    {
        // Given
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, registrationMode: RegistrationModes.OpenWithInvites);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId));

        // Then
        Assert.Equal(RegistrationModes.OpenWithInvites, output.Data!.RegistrationMode);
        Assert.True(output.Data.SelfRegistrationEnabled);
    }

    [UnitFact]
    public async Task GivenAClosedScope_WhenGoogleEnabled_ThenConflictAndGoogleStaysOff()
    {
        // Given a Closed scope (FR-RI-03: Google sign-in needs a mode other than Closed)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, registrationMode: RegistrationModes.Closed);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, enabled: true));

        // Then the mode is not opened to make room for it
        Assert.Equal([ScopeMessages.GoogleSignInRequiresOpenRegistration], output.Errors);
        var stored = await StoredAsync(scopes, scope);
        Assert.False(stored.GoogleSignInEnabled);
        Assert.Equal(RegistrationModes.Closed, stored.RegistrationMode);
        Assert.Equal(s_seededUpdatedAt, stored.UpdatedAt);
    }

    [UnitFact]
    public async Task GivenAScopeClosedAfterTheRead_WhenGoogleEnabled_ThenConflict()
    {
        // Given the scope closed between the handler's read and its write
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var atomicWrites = new InMemoryAtomicWrites { BeforeScopeWrite = s => s.RegistrationMode = RegistrationModes.Closed };
        var handler = new SetGoogleSignInCommandHandler(ValidValidator().Object, scopes, atomicWrites, OwnershipChecker());

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, enabled: true));

        // Then
        Assert.Equal([ScopeMessages.GoogleSignInRequiresOpenRegistration], output.Errors);
        Assert.False((await StoredAsync(scopes, scope)).GoogleSignInEnabled);
    }

    [UnitFact]
    public async Task GivenAScopeDeletedAfterTheRead_WhenGoogleEnabled_ThenScopeNotFound()
    {
        // Given a Closed scope deleted between the handler's read and its write
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, registrationMode: RegistrationModes.Closed);
        var atomicWrites = new InMemoryAtomicWrites { BeforeScopeWrite = s => s.IsDeleted = true };
        var handler = new SetGoogleSignInCommandHandler(ValidValidator().Object, scopes, atomicWrites, OwnershipChecker());

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, enabled: true));

        // Then the deletion is the answer, not the Closed conflict
        Assert.Equal([ScopeMessages.ScopeNotFound], output.Errors);
    }

    [UnitFact]
    public async Task GivenAClosedScope_WhenGoogleDisabled_ThenOk()
    {
        // Given
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, registrationMode: RegistrationModes.Closed);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, enabled: false));

        // Then turning it off is always allowed
        Assert.True(output.Success);
        Assert.False(output.Data!.GoogleSignInEnabled);
    }

    [UnitFact]
    public async Task GivenFlagAlreadyAtRequestedValue_WhenHandlingSetGoogleSignIn_ThenRequestSucceedsAndFlagIsUnchanged()
    {
        // Given a scope already enabled, asked to enable again — PUT is idempotent and UC-24 defines
        // no alternative flow for it, so it is the plain main flow
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, googleSignInEnabled: true);
        var handler = Handler(scopes);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, enabled: true));

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.GoogleSignInEnabled);
        Assert.Contains(ScopeMessages.GoogleSignInUpdatedSuccessfully, output.Messages);
        Assert.True((await StoredAsync(scopes, scope)).GoogleSignInEnabled);
    }

    [UnitFact]
    public async Task GivenUnknownScope_WhenHandlingSetGoogleSignIn_ThenScopeNotFoundIsReported()
    {
        // Given an empty store (AF-24a)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var handler = Handler(scopes);

        // When
        var output = await handler.HandleAsync(Command(Guid.NewGuid()));

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.ScopeNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenLogicallyDeletedScope_WhenHandlingSetGoogleSignIn_ThenScopeNotFoundIsReported()
    {
        // Given a scope withdrawn from service (AF-24a) — enabling it could never take effect anyway,
        // FR-GO-13 refuses Google sign-in for a deleted scope
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, isDeleted: true);
        var handler = Handler(scopes);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, enabled: true));

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.ScopeNotFound, output.Errors);

        var stored = await StoredAsync(scopes, scope);
        Assert.False(stored.GoogleSignInEnabled);
        Assert.Equal(s_seededUpdatedAt, stored.UpdatedAt);
    }

    [UnitFact]
    public async Task GivenScopeAdminNotOwningTheScope_WhenHandlingSetGoogleSignIn_ThenNotScopeOwnerIsReported()
    {
        // Given a Scope Admin the ownership checker rejects (AF-24b)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes);
        var handler = Handler(scopes, allowed: false);

        // When
        var output = await handler.HandleAsync(
            Command(scope.PublicId, enabled: true, Roles.ScopeAdmin, Guid.NewGuid()));

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.NotScopeOwner, output.Errors);

        var stored = await StoredAsync(scopes, scope);
        Assert.False(stored.GoogleSignInEnabled);
        Assert.Equal(s_seededUpdatedAt, stored.UpdatedAt);
    }

    [UnitFact]
    public async Task GivenEnabledNotSupplied_WhenHandlingSetGoogleSignIn_ThenEnabledRequiredIsReported()
    {
        // Given a validator reporting the AF-24c failure: without it, a body omitting `enabled` would
        // bind to false and silently disable the setting (NFR-10)
        var validator = new Mock<IValidator<SetGoogleSignInCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<SetGoogleSignInCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult([new ValidationFailure("Enabled", ScopeMessages.EnabledRequired)]));
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = await SeedScopeAsync(scopes, googleSignInEnabled: true);
        var handler = Handler(scopes, validator: validator);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, enabled: null));

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.EnabledRequired, output.Errors);

        var stored = await StoredAsync(scopes, scope);
        Assert.True(stored.GoogleSignInEnabled);
        Assert.Equal(s_seededUpdatedAt, stored.UpdatedAt);
    }
}
