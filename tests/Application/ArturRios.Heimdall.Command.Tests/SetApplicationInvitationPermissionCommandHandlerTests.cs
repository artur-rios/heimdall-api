using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;
using Application = ArturRios.Heimdall.Domain.Entities.Application;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for SetApplicationInvitationPermissionCommandHandler (UC-83, FR-AP-17): the request says which value
// to set (AF-83a), the application lives in the addressed scope (AF-83b), the actor owns the scope or is a System
// Admin (AF-83c) and the scope's account is not suspended (AF-83d), and the flag is written both ways. That any
// owner of the scope may set it, not only the application's own owner, is the ownership checker's rule and is
// shown end to end by ApplicationControllerInvitationPermissionTests.
public class SetApplicationInvitationPermissionCommandHandlerTests
{
    private readonly AsyncFakeRepository<Application, long> _applications = new();

    private SetApplicationInvitationPermissionCommandHandler Handler(ScopeAccess access = ScopeAccess.Allowed)
    {
        var ownership = new Mock<IScopeOwnershipChecker>();
        ownership
            .Setup(c => c.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), ScopeIntents.Change,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(access);

        return new SetApplicationInvitationPermissionCommandHandler(
            new SetApplicationInvitationPermissionCommandValidator(), _applications, InMemoryAtomicWrites.Instance,
            ownership.Object);
    }

    private async Task<Application> SeedAsync(
        bool mayInvite = false, bool isDeleted = false, bool scopeDeleted = false)
    {
        var scope = new Scope { Id = 4, PublicId = Guid.NewGuid(), Name = "Moneta", IsDeleted = scopeDeleted };
        var application = new Application
        {
            PublicId = Guid.NewGuid(),
            Name = "Moneta API",
            ScopeId = scope.Id,
            Scope = scope,
            CanSendRegistrationInvitations = mayInvite,
            IsDeleted = isDeleted,
            UpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        await _applications.CreateAsync(application);
        return application;
    }

    private static SetApplicationInvitationPermissionCommand Command(
        Application application, bool? enabled, Roles role = Roles.ScopeAdmin, Guid? scopeId = null) => new()
        {
            ScopeId = scopeId ?? application.Scope.PublicId,
            Id = application.PublicId,
            Enabled = enabled,
            ActingRole = (int)role,
            ActingPersonId = Guid.NewGuid()
        };

    private static int StatusOf(string message) => ApplicationMessageMap.StatusCodes[message];

    [UnitFact]
    public async Task GivenAnOwnerOfTheScope_WhenEnabling_ThenTheApplicationMaySend()
    {
        // Given
        var application = await SeedAsync();

        // When
        var output = await Handler().HandleAsync(Command(application, true));

        // Then
        Assert.True(output.Success);
        Assert.Contains(ApplicationMessages.InvitationPermissionUpdated, output.Messages);
        Assert.Equal(HttpStatusCodes.Ok, StatusOf(ApplicationMessages.InvitationPermissionUpdated));
        Assert.Equal(application.PublicId, output.Data!.Id);
        Assert.True(output.Data.CanSendRegistrationInvitations);
        Assert.True(application.CanSendRegistrationInvitations);
        Assert.True(application.UpdatedAt > new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [UnitFact]
    public async Task GivenASystemAdmin_WhenDisabling_ThenTheApplicationMayNotSend()
    {
        // Given
        var application = await SeedAsync(mayInvite: true);

        // When
        var output = await Handler().HandleAsync(Command(application, false, Roles.SystemAdmin));

        // Then
        Assert.True(output.Success);
        Assert.False(output.Data!.CanSendRegistrationInvitations);
        Assert.False(application.CanSendRegistrationInvitations);
    }

    [UnitFact]
    public async Task GivenTheValueItAlreadyHas_WhenSet_ThenOkAndUnchanged()
    {
        // Given
        var application = await SeedAsync(mayInvite: true);

        // When
        var output = await Handler().HandleAsync(Command(application, true));

        // Then the PUT is idempotent
        Assert.True(output.Success);
        Assert.True(application.CanSendRegistrationInvitations);
    }

    [UnitFact]
    public async Task GivenAScopeAdminNotOwningTheScope_WhenEnabling_ThenForbidden()
    {
        // Given
        var application = await SeedAsync();

        // When
        var output = await Handler(ScopeAccess.Denied).HandleAsync(Command(application, true));

        // Then (AF-83c) nothing is written
        Assert.False(output.Success);
        Assert.Contains(ApplicationMessages.NotScopeOwner, output.Errors);
        Assert.Equal(HttpStatusCodes.Forbidden, StatusOf(ApplicationMessages.NotScopeOwner));
        Assert.False(application.CanSendRegistrationInvitations);
    }

    [UnitFact]
    public async Task GivenASuspendedAccount_WhenEnabling_ThenPaymentRequired()
    {
        // Given
        var application = await SeedAsync();

        // When
        var output = await Handler(ScopeAccess.Suspended).HandleAsync(Command(application, true));

        // Then (AF-83d)
        Assert.False(output.Success);
        Assert.Contains(CustomerAccountMessages.AccountSuspended, output.Errors);
        Assert.False(application.CanSendRegistrationInvitations);
    }

    [UnitTheory]
    [InlineData("missing")]
    [InlineData("deleted")]
    [InlineData("scopeDeleted")]
    [InlineData("otherScope")]
    public async Task GivenAnApplicationNotLiveInTheAddressedScope_WhenEnabling_ThenNotFound(string cause)
    {
        // Given
        var application = await SeedAsync(isDeleted: cause == "deleted", scopeDeleted: cause == "scopeDeleted");
        var command = Command(application, true, scopeId: cause == "otherScope" ? Guid.NewGuid() : null);

        if (cause == "missing")
        {
            command.Id = Guid.NewGuid();
        }

        // When
        var output = await Handler().HandleAsync(command);

        // Then (AF-83b)
        Assert.False(output.Success);
        Assert.Contains(ApplicationMessages.ApplicationNotFound, output.Errors);
        Assert.False(application.CanSendRegistrationInvitations);
    }

    [UnitFact]
    public async Task GivenNoEnabled_WhenSent_ThenBadRequest()
    {
        // Given
        var application = await SeedAsync();

        // When
        var output = await Handler().HandleAsync(Command(application, null));

        // Then (AF-83a) an omitted value never turns the permission off
        Assert.False(output.Success);
        Assert.Contains(ApplicationMessages.EnabledRequired, output.Errors);
        Assert.Equal(HttpStatusCodes.BadRequest, StatusOf(ApplicationMessages.EnabledRequired));
    }
}
