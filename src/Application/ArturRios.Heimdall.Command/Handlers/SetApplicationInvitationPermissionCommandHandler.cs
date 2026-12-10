using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="SetApplicationInvitationPermissionCommand" /> (UC-83, FR-AP-17): the request says which
///     value to set (AF-83a); the application lives, not deleted, in the addressed scope, itself not deleted
///     (AF-83b); a Scope Admin owns that scope, as any owner may, not only the application's own (AF-83c), and the
///     scope's account does not refuse them (AF-83d); then the flag is written.
/// </summary>
/// <remarks>
///     The consent is the scope's, since the invitations are into the scope, so it follows the scope's ownership
///     rather than UC-18's "only the application's owner". The scope's registration mode is not checked: a send
///     checks it at the time (AF-64f), and a scope may change its mode after the permission is set. Turning the
///     permission off leaves the invitations the application already sent working (the owner's ruling).
/// </remarks>
public class SetApplicationInvitationPermissionCommandHandler(
    IValidator<SetApplicationInvitationPermissionCommand> validator,
    IAsyncReadOnlyRepository<Application, long> applicationReader,
    IAtomicWrites atomicWrites,
    IScopeOwnershipChecker scopeOwnership)
    : ICommandHandlerAsync<SetApplicationInvitationPermissionCommand, SetApplicationInvitationPermissionCommandOutput>
{
    public async Task<DataOutput<SetApplicationInvitationPermissionCommandOutput?>> HandleAsync(
        SetApplicationInvitationPermissionCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<SetApplicationInvitationPermissionCommandOutput?>.New;

        // AF-83a.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-83b: the route's scope qualifies the lookup, as UC-17's and UC-18's do.
        var application = await applicationReader.Query()
            .Include(x => x.Scope)
            .FirstOrDefaultAsync(x =>
                x.PublicId == command.Id && x.Scope.PublicId == command.ScopeId && !x.IsDeleted &&
                !x.Scope.IsDeleted, cancellationToken);

        if (application is null)
        {
            return output.WithError(ApplicationMessages.ApplicationNotFound);
        }

        // AF-83c, AF-83d: a System Admin bypasses; anyone else must own the scope, unrefused by its account.
        var scopeAccess = await scopeOwnership.CheckAsync(
            command.ActingRole, command.ActingPersonId, application.ScopeId, ScopeIntents.Change, cancellationToken);

        if (scopeAccess != ScopeAccess.Allowed)
        {
            return output.WithError(scopeAccess == ScopeAccess.Suspended
                ? CustomerAccountMessages.AccountSuspended
                : ApplicationMessages.NotScopeOwner);
        }

        // The flag alone, and only while neither is deleted: a deletion landing after the read above is AF-83b.
        if (!await atomicWrites.TrySetApplicationInvitationPermissionAsync(
                application, command.Enabled!.Value, DateTime.UtcNow))
        {
            return output.WithError(ApplicationMessages.ApplicationNotFound);
        }

        return output
            .WithData(new SetApplicationInvitationPermissionCommandOutput
            {
                Id = application.PublicId,
                CanSendRegistrationInvitations = application.CanSendRegistrationInvitations
            })
            .WithMessage(ApplicationMessages.InvitationPermissionUpdated);
    }
}
