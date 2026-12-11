using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="RevokeRegistrationInvitationCommand" /> (UC-66, FR-RI-17): for a scope, finds it live
///     (AF-66a) and checks the actor may manage it (AF-66b); finds the invitation among the target's alone
///     (AF-66c); then revokes it by one conditional write that takes only while it is open, naming in a 409 why it
///     was not (AF-66d to AF-66f).
/// </summary>
/// <remarks>
///     The reason follows <see cref="RegistrationInvitation.StatusAt" />'s precedence, so one both revoked and past
///     its expiry is reported expired, as the listing shows it, and an exhausted one is reported expired too. When
///     the write is refused after the invitation looked open — a racing use, revocation or expiry — it is read
///     again and the reason is whatever it has become.
/// </remarks>
public class RevokeRegistrationInvitationCommandHandler(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<RegistrationInvitation, long> invitationReader,
    IScopeOwnershipChecker scopeOwnership,
    IApplicationActorChecker applications,
    IRegistrationInvitations invitations)
    : ICommandHandlerAsync<RevokeRegistrationInvitationCommand, RevokeRegistrationInvitationCommandOutput>
{
    public async Task<DataOutput<RevokeRegistrationInvitationCommandOutput?>> HandleAsync(
        RevokeRegistrationInvitationCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<RevokeRegistrationInvitationCommandOutput?>.New;
        long? targetScopeId = null;
        long? sendingApplicationId = null;

        if (command.ActingApplication is { } principal)
        {
            // FR-AP-18: an application revokes in its own scope, and only what it sent.
            if (command.ScopeId is not { } applicationScopeId)
            {
                return output.WithError(ApplicationTokenMessages.TokenNotAccepted);
            }

            var check = await applications.CheckInvitationsAsync(principal, applicationScopeId, cancellationToken);

            if (check.Application is not { } application)
            {
                return output.WithError(check.Access == ApplicationActorAccess.Forbidden
                    ? RegistrationInvitationMessages.ApplicationMayNotInvite
                    : ApplicationTokenMessages.TokenNotAccepted);
            }

            targetScopeId = application.ScopeId;
            sendingApplicationId = application.Id;
        }
        else if (command.ScopeId is { } scopeId)
        {
            // AF-66a, then AF-66b, in FR-RI-04's order: a stranger learns nothing about a scope that is gone.
            var scope = await scopeReader.Query()
                .FirstOrDefaultAsync(x => x.PublicId == scopeId && !x.IsDeleted, cancellationToken);

            if (scope is null)
            {
                return output.WithError(ScopeMessages.ScopeNotFound);
            }

            var scopeAccess = await scopeOwnership.CheckAsync(
                command.ActingRole,
                command.ActingPersonId,
                scope.Id,
                ScopeIntents.Delete,
                cancellationToken);
            if (scopeAccess != ScopeAccess.Allowed)
            {
                return output.WithError(scopeAccess == ScopeAccess.Suspended
                    ? CustomerAccountMessages.AccountSuspended
                    : ScopeMessages.NotScopeOwner);
            }

            targetScopeId = scope.Id;
        }

        // AF-66c: another target's invitation is as absent as an unknown one, and so, to an application, is one it
        // did not send.
        var invitation = await FindAsync(command.InvitationId, targetScopeId, sendingApplicationId, cancellationToken);

        if (invitation is null)
        {
            return output.WithError(RegistrationInvitationMessages.InvitationNotFound);
        }

        var now = DateTime.UtcNow;

        if (invitation.StatusAt(now) == RegistrationInvitationStatuses.Pending &&
            await invitations.TryRevokeAsync(invitation, now))
        {
            return output
                .WithData(new RevokeRegistrationInvitationCommandOutput { Id = invitation.PublicId })
                .WithMessage(RegistrationInvitationMessages.InvitationRevoked);
        }

        // AF-66d to AF-66f: say why, from the row as it is now rather than as it was read.
        var current = await FindAsync(command.InvitationId, targetScopeId, sendingApplicationId, cancellationToken);

        if (current is null)
        {
            return output.WithError(RegistrationInvitationMessages.InvitationNotFound);
        }

        return output.WithError(current.StatusAt(DateTime.UtcNow) switch
        {
            RegistrationInvitationStatuses.Used => RegistrationInvitationMessages.InvitationAlreadyUsed,
            RegistrationInvitationStatuses.Revoked => RegistrationInvitationMessages.InvitationAlreadyRevoked,
            _ => RegistrationInvitationMessages.InvitationAlreadyExpired
        });
    }

    private Task<RegistrationInvitation?> FindAsync(
        Guid publicId, long? scopeId, long? sendingApplicationId, CancellationToken cancellationToken) =>
        invitationReader.Query().FirstOrDefaultAsync(x =>
            x.PublicId == publicId && x.ScopeId == scopeId &&
            (sendingApplicationId == null || x.InvitedByApplicationId == sendingApplicationId), cancellationToken);
}
