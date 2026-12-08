using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="DeleteScopePermissionCommand" /> (UC-34, FR-SP-07): locates the permission
///     inside the addressed scope (AF-34a), enforces the acting role's rule — a System Admin may
///     delete any permission, anyone else only one whose scope they own (AF-34e) — serves an
///     already-deleted permission as an idempotent no-op (AF-34b), and otherwise sets
///     <c>IsDeleted = true</c> and stamps <c>UpdatedAt</c>. Nothing cascades: a scope permission owns
///     no dependent row. All failures are returned as errors on the <see cref="DataOutput{T}" />
///     rather than thrown.
/// </summary>
public class DeleteScopePermissionCommandHandler(
    IAsyncReadOnlyRepository<ScopePermission, long> permissionReader,
    IAsyncRepository<ScopePermission, long> permissionWriter,
    IScopeOwnershipChecker scopeOwnership)
    : ICommandHandlerAsync<DeleteScopePermissionCommand, DeleteScopePermissionCommandOutput>
{
    public async Task<DataOutput<DeleteScopePermissionCommandOutput?>> HandleAsync(
        DeleteScopePermissionCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<DeleteScopePermissionCommandOutput?>.New;

        // AF-34a: the permission must exist inside the addressed scope. The lookup deliberately omits
        // the !IsDeleted filter UC-33 applies, so an already-deleted permission is found and served
        // idempotently by AF-34b below rather than reported as not found. The route's scopeId
        // qualifies it: a permission that lives in another scope is not the resource this path
        // addresses. Checked before authorization so AF-34a and AF-34e both stay observable.
        var permission = await permissionReader.Query()
            .Include(x => x.Scope)
            .FirstOrDefaultAsync(x => x.PublicId == command.Id && x.Scope.PublicId == command.ScopeId, cancellationToken);

        if (permission is null)
        {
            return output.WithError(ScopePermissionMessages.ScopePermissionNotFound);
        }

        // AF-34e: a System Admin may delete any scope's permission; anyone else must own the scope.
        // Runs before AF-34b so an already-deleted permission cannot be used to probe for scopes the
        // caller may not act on.
        var scopeAccess = await scopeOwnership.CheckAsync(
            command.ActingRole,
            command.ActingPersonId,
            permission.ScopeId,
            ScopeIntents.Delete,
            cancellationToken);
        if (scopeAccess != ScopeAccess.Allowed)
        {
            return output.WithError(scopeAccess == ScopeAccess.Suspended
                ? CustomerAccountMessages.AccountSuspended
                : ScopePermissionMessages.NotScopeOwner);
        }

        // AF-34b: already deleted by an earlier call, so there is nothing to write. It cannot have
        // arrived here from its scope: logically deleting a scope (UC-04) does not cascade to its
        // permissions. UpdatedAt is left alone — the row already carries the requested state, and
        // re-stamping it would misreport when the deletion happened.
        if (permission.IsDeleted)
        {
            return output
                .WithData(new DeleteScopePermissionCommandOutput
                {
                    Id = permission.PublicId,
                    AlreadyDeleted = true
                })
                .WithMessage(ScopePermissionMessages.ScopePermissionDeletedSuccessfully);
        }

        // UC-34 step 3: flip the flag and stamp UpdatedAt (no DB trigger maintains it).
        permission.IsDeleted = true;
        permission.UpdatedAt = DateTime.UtcNow;

        var update = await permissionWriter.UpdateAsync(permission, cancellationToken);

        if (!update.Success)
        {
            return output.WithErrors(update.Errors);
        }

        // UC-34 step 4.
        return output
            .WithData(new DeleteScopePermissionCommandOutput
            {
                Id = permission.PublicId,
                AlreadyDeleted = false
            })
            .WithMessage(ScopePermissionMessages.ScopePermissionDeletedSuccessfully);
    }
}
