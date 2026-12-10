using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for RevokeRegistrationInvitationCommandHandler (UC-66, FR-RI-17): the scope and its ownership
// (AF-66a, AF-66b), the invitation among the target's alone (AF-66c), the conditional write, and the 409's
// reason following StatusAt's precedence (AF-66d to AF-66f). The role gates are the controller's.
public class RevokeRegistrationInvitationCommandHandlerTests
{
    private static readonly DateTime s_now = DateTime.UtcNow;

    private readonly AsyncFakeRepository<Scope, long> _scopes = new();
    private readonly AsyncFakeRepository<RegistrationInvitation, long> _invitations = new();
    private readonly Mock<IApplicationActorChecker> _applications = new(MockBehavior.Strict);

    private RevokeRegistrationInvitationCommandHandler Handler(bool owner = true)
    {
        var ownership = new Mock<IScopeOwnershipChecker>();
        ownership
            .Setup(c => c.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), ScopeIntents.Delete, It.IsAny<CancellationToken>()))
            .ReturnsAsync(owner ? ScopeAccess.Allowed : ScopeAccess.Denied);

        return new RevokeRegistrationInvitationCommandHandler(
            _scopes, _invitations, ownership.Object, _applications.Object,
            new InMemoryRegistrationInvitations(_invitations));
    }

    private async Task<Scope> ScopeAsync(bool isDeleted = false)
    {
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Acme",
            RegistrationMode = RegistrationModes.InviteOnly,
            IsDeleted = isDeleted
        };
        await _scopes.CreateAsync(scope);
        return scope;
    }

    private async Task<RegistrationInvitation> InvitationAsync(
        Scope? scope, DateTime? expiresAt = null, DateTime? usedAt = null, DateTime? revokedAt = null, int failedAttempts = 0)
    {
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope?.Id,
            Kind = scope?.Id is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser,
            Email = "invitee@test.local",
            CodeHash = Guid.NewGuid().ToString("N"),
            CreatedAt = s_now.AddDays(-10),
            ExpiresAt = expiresAt ?? s_now.AddDays(1),
            UsedAt = usedAt,
            RevokedAt = revokedAt,
            FailedAttempts = failedAttempts
        };
        await _invitations.CreateAsync(invitation);
        return invitation;
    }

    private static RevokeRegistrationInvitationCommand Command(Scope? scope, RegistrationInvitation invitation) => new()
    {
        ScopeId = scope?.PublicId,
        InvitationId = invitation.PublicId,
        ActingRole = (int)Roles.SystemAdmin,
        ActingPersonId = Guid.NewGuid()
    };

    private static int StatusOf(string message) => RegistrationInvitationMessageMap.StatusCodes[message];

    [UnitFact]
    public async Task GivenAnOpenInvitation_WhenRevoked_ThenOkAndItsRevokedAtIsSet()
    {
        // Given
        var scope = await ScopeAsync();
        var invitation = await InvitationAsync(scope);

        // When
        var output = await Handler().HandleAsync(Command(scope, invitation));

        // Then
        Assert.True(output.Success);
        Assert.Contains(RegistrationInvitationMessages.InvitationRevoked, output.Messages);
        Assert.Equal(invitation.PublicId, output.Data!.Id);
        Assert.NotNull(invitation.RevokedAt);
    }

    [UnitFact]
    public async Task GivenAnOpenHeimdallInvitation_WhenRevokedWithoutAScope_ThenOk()
    {
        // Given
        var invitation = await InvitationAsync(null);

        // When
        var output = await Handler().HandleAsync(Command(null, invitation));

        // Then
        Assert.True(output.Success);
        Assert.NotNull(invitation.RevokedAt);
    }

    [UnitFact]
    public async Task GivenAnotherScopesInvitation_WhenRevoked_ThenNotFound()
    {
        // Given
        var scope = await ScopeAsync();
        var other = await ScopeAsync();
        var theirs = await InvitationAsync(other);
        var heimdalls = await InvitationAsync(null);

        // When
        var scopeOutput = await Handler().HandleAsync(Command(scope, theirs));
        var heimdallOutput = await Handler().HandleAsync(Command(null, theirs));
        var crossOutput = await Handler().HandleAsync(Command(scope, heimdalls));
        var unknown = await Handler().HandleAsync(
            new RevokeRegistrationInvitationCommand { ScopeId = scope.PublicId, InvitationId = Guid.NewGuid() });

        // Then nothing changed, and every answer is the same 404
        foreach (var output in new[] { scopeOutput, heimdallOutput, crossOutput, unknown })
        {
            Assert.Equal(RegistrationInvitationMessages.InvitationNotFound, Assert.Single(output.Errors));
            Assert.Equal(404, StatusOf(output.Errors.First()));
        }

        Assert.Null(theirs.RevokedAt);
        Assert.Null(heimdalls.RevokedAt);
    }

    [UnitFact]
    public async Task GivenAUsedInvitation_WhenRevoked_ThenConflictWithAlreadyUsed()
    {
        // Given
        var scope = await ScopeAsync();
        var invitation = await InvitationAsync(scope, usedAt: s_now);

        // When
        var output = await Handler().HandleAsync(Command(scope, invitation));

        // Then
        Assert.Equal(RegistrationInvitationMessages.InvitationAlreadyUsed, Assert.Single(output.Errors));
        Assert.Equal(409, StatusOf(output.Errors.First()));
        Assert.Null(invitation.RevokedAt);
    }

    [UnitFact]
    public async Task GivenARevokedInvitation_WhenRevoked_ThenConflictWithAlreadyRevoked()
    {
        // Given
        var scope = await ScopeAsync();
        var revokedAt = s_now.AddHours(-1);
        var invitation = await InvitationAsync(scope, revokedAt: revokedAt);

        // When
        var output = await Handler().HandleAsync(Command(scope, invitation));

        // Then and its revocation is not moved
        Assert.Equal(RegistrationInvitationMessages.InvitationAlreadyRevoked, Assert.Single(output.Errors));
        Assert.Equal(409, StatusOf(output.Errors.First()));
        Assert.Equal(revokedAt, invitation.RevokedAt);
    }

    [UnitFact]
    public async Task GivenAnExpiredInvitation_WhenRevoked_ThenConflictWithAlreadyExpired()
    {
        // Given one that ran out, and one that is revoked and also past its expiry
        var scope = await ScopeAsync();
        var expired = await InvitationAsync(scope, expiresAt: s_now.AddHours(-1));
        var revokedAfterExpiry = await InvitationAsync(scope, expiresAt: s_now.AddDays(-2), revokedAt: s_now.AddDays(-1));

        // When
        var expiredOutput = await Handler().HandleAsync(Command(scope, expired));
        var revokedOutput = await Handler().HandleAsync(Command(scope, revokedAfterExpiry));

        // Then both say expired, as the listing does
        Assert.Equal(RegistrationInvitationMessages.InvitationAlreadyExpired, Assert.Single(expiredOutput.Errors));
        Assert.Equal(RegistrationInvitationMessages.InvitationAlreadyExpired, Assert.Single(revokedOutput.Errors));
        Assert.Equal(409, StatusOf(RegistrationInvitationMessages.InvitationAlreadyExpired));
        Assert.Null(expired.RevokedAt);
    }

    [UnitFact]
    public async Task GivenAnExhaustedInvitation_WhenRevoked_ThenConflictWithAlreadyExpired()
    {
        // Given
        var scope = await ScopeAsync();
        var invitation = await InvitationAsync(scope, failedAttempts: RegistrationInvitation.MaxFailedAttempts);

        // When
        var output = await Handler().HandleAsync(Command(scope, invitation));

        // Then
        Assert.Equal(RegistrationInvitationMessages.InvitationAlreadyExpired, Assert.Single(output.Errors));
        Assert.Null(invitation.RevokedAt);
    }

    [UnitFact]
    public async Task GivenAMissingOrDeletedScope_WhenRevoked_ThenScopeNotFound()
    {
        // Given
        var deleted = await ScopeAsync(isDeleted: true);
        var invitation = await InvitationAsync(deleted);

        // When
        var deletedOutput = await Handler().HandleAsync(Command(deleted, invitation));
        var missingOutput = await Handler().HandleAsync(new RevokeRegistrationInvitationCommand
        {
            ScopeId = Guid.NewGuid(),
            InvitationId = invitation.PublicId
        });

        // Then (AF-66a)
        Assert.Equal(ScopeMessages.ScopeNotFound, Assert.Single(deletedOutput.Errors));
        Assert.Equal(ScopeMessages.ScopeNotFound, Assert.Single(missingOutput.Errors));
        Assert.Null(invitation.RevokedAt);
    }

    [UnitFact]
    public async Task GivenANonOwner_WhenRevoked_ThenNotScopeOwnerAndNothingChanges()
    {
        // Given
        var scope = await ScopeAsync();
        var invitation = await InvitationAsync(scope);

        // When
        var output = await Handler(owner: false).HandleAsync(Command(scope, invitation));

        // Then (AF-66b)
        Assert.Equal(ScopeMessages.NotScopeOwner, Assert.Single(output.Errors));
        Assert.Null(invitation.RevokedAt);
    }

    // FR-AP-18: an application revokes only the invitations it sent.

    private static readonly ApplicationTokenPrincipal s_token =
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(10));

    private void TheGateAllows(Scope scope) =>
        _applications
            .Setup(c => c.CheckInvitationsAsync(s_token, scope.PublicId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApplicationActorCheck(ApplicationActorAccess.Allowed,
                new LiveApplication(42, s_token.ApplicationId, "Moneta", scope.Id, scope.PublicId,
                    s_token.CredentialId, true)));

    private async Task<RegistrationInvitation> ApplicationsInvitationAsync(Scope scope)
    {
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = "seller@test.local",
            CodeHash = Guid.NewGuid().ToString("N"),
            CreatedAt = s_now.AddDays(-1),
            ExpiresAt = s_now.AddDays(1),
            InvitedByApplicationId = 42
        };
        await _invitations.CreateAsync(invitation);
        return invitation;
    }

    private static RevokeRegistrationInvitationCommand ApplicationCommand(Scope scope, RegistrationInvitation invitation) =>
        new() { ScopeId = scope.PublicId, InvitationId = invitation.PublicId, ActingApplication = s_token };

    [UnitFact]
    public async Task GivenItsOwnPendingInvitation_WhenTheApplicationRevokes_ThenRevoked()
    {
        // Given
        var scope = await ScopeAsync();
        var invitation = await ApplicationsInvitationAsync(scope);
        TheGateAllows(scope);

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, invitation));

        // Then
        Assert.True(output.Success);
        Assert.Contains(RegistrationInvitationMessages.InvitationRevoked, output.Messages);
        Assert.NotNull(invitation.RevokedAt);
    }

    [UnitFact]
    public async Task GivenAPersonsInvitation_WhenTheApplicationRevokes_ThenNotFound()
    {
        // Given an invitation a person sent
        var scope = await ScopeAsync();
        var invitation = await InvitationAsync(scope);
        TheGateAllows(scope);

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, invitation));

        // Then it is as absent to the application as another scope's
        Assert.Contains(RegistrationInvitationMessages.InvitationNotFound, output.Errors);
        Assert.Equal(HttpStatusCodes.NotFound, StatusOf(RegistrationInvitationMessages.InvitationNotFound));
        Assert.Null(invitation.RevokedAt);
    }

    [UnitFact]
    public async Task GivenAnApplicationTheGateForbids_WhenRevoking_ThenForbiddenAndNothingWritten()
    {
        // Given
        var scope = await ScopeAsync();
        var invitation = await ApplicationsInvitationAsync(scope);
        _applications
            .Setup(c => c.CheckInvitationsAsync(s_token, scope.PublicId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApplicationActorCheck(ApplicationActorAccess.Forbidden, null));

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, invitation));

        // Then
        Assert.Contains(RegistrationInvitationMessages.ApplicationMayNotInvite, output.Errors);
        Assert.Null(invitation.RevokedAt);
    }
}
