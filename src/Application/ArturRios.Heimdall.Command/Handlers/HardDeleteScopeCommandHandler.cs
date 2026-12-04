using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="HardDeleteScopeCommand" /> (UC-05): locates the scope (AF-05a), then
///     permanently deletes its Users (via <c>SCOPE_USER</c>), Google Users, and applications, and
///     finally the scope itself — whose <c>ON DELETE CASCADE</c> foreign keys remove the
///     <c>SCOPE_OWNER</c>/<c>SCOPE_USER</c> join rows and any remaining scope permissions. Owner
///     person records (<c>ScopeAdmin</c>s) are never removed. The response reports the totals of
///     the scope's members and permissions, counted regardless of their individual deletion state.
///     A failure is returned as errors on the <see cref="DataOutput{T}" /> or, from a set-based
///     statement, thrown; either way nothing is kept.
/// </summary>
/// <remarks>
///     <para>
///         Before anything is removed, the <c>PublicId</c> of every member person and Google User about
///         to go is tombstoned (<see cref="ErasedSubject" />, NFR-21, #195), one per row, in one write.
///         Audit entries name their target by that bare id, so without the tombstone nothing would say,
///         once the rows are gone, that those entries name people whose targets must be cleared. The
///         scope's own id is not tombstoned: a scope is not a person, and its entries stay as recorded.
///         A retry writes them again without error.
///     </para>
///     <para>
///         <b>All or nothing</b> (#212). The tombstones, the members and the scope are removed in one
///         <see cref="IWriteTransactions" /> transaction, committed only once the scope is gone, so a
///         failure at any step leaves the scope with every member it had, and no tombstone for a live
///         row.
///     </para>
///     <para>
///         <b>Only the ids</b> (#204). The members are never loaded: their ids and public ids are
///         projected, which is all the tombstones and the deletes need, and
///         <see cref="IScopeCascades.DeleteMembersAsync" /> removes them by id a bounded batch per statement,
///         inside the same transaction, so a large tenant neither fills the request's memory with whole
///         rows — password hashes included — nor sends one statement per member.
///     </para>
///     <para>
///         <b>Under the scope's lock</b> (#202). The transaction first locks the scope's row
///         (<see cref="IInvariantLocks" />), which every writer that can take an owner out of the scope
///         also holds, and reads the scope again under it. So the deletion and an owner change of the same
///         scope run one after the other: an owner removal that follows finds the scope gone (AF-22a),
///         and the deletion never acts on a scope another request removed after it was read.
///     </para>
/// </remarks>
public class HardDeleteScopeCommandHandler(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncRepository<Scope, long> scopeWriter,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
    IAsyncReadOnlyRepository<Application, long> applicationReader,
    IAsyncReadOnlyRepository<ScopePermission, long> scopePermissionReader,
    IErasedSubjects erasedSubjects,
    IScopeCascades scopeCascades,
    IWriteTransactions transactions,
    IInvariantLocks locks,
    ICustomerScopeCascade customerCascade)
    : ICommandHandlerAsync<HardDeleteScopeCommand, HardDeleteScopeCommandOutput>
{
    public async Task<DataOutput<HardDeleteScopeCommandOutput?>> HandleAsync(HardDeleteScopeCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<HardDeleteScopeCommandOutput?>.New;

        // Step 2 (AF-05a): locate the scope in ANY deletion state — an already logically-deleted
        // scope can still be hard-deleted.
        var scope = await scopeReader.Query().FirstOrDefaultAsync(x => x.PublicId == command.Id, cancellationToken);

        if (scope is null)
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        // Steps 3-6 land together or not at all (#212): leaving this block by any return or exception
        // before the commit rolls every one of them back.
        await using var transaction = await transactions.BeginAsync();
        await locks.LockAsync([scope.Id]);

        // Read again under the lock: a hard delete that committed since the read above answers AF-05a.
        if (!await scopeReader.Query().AnyAsync(x => x.Id == scope.Id, cancellationToken))
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        var scopePermissionCount = await scopePermissionReader.Query()
            .CountAsync(p => p.ScopeId == scope.Id, cancellationToken);

        // Steps 3-6: the members tombstoned and deleted, then the scope (ScopePurge).
        var purge = await ScopePurge.PurgeAsync(
            scope, scopeWriter, personReader, googleUserReader, applicationReader, erasedSubjects, scopeCascades,
            cancellationToken);

        if (purge.Errors.Count > 0)
        {
            return output.WithErrors(purge.Errors);
        }

        // A holderless account this was the last scope of goes with it (UC-82).
        await customerCascade.DeleteIfOrphanedAsync(scope.CustomerAccountId);

        await transaction.CommitAsync();

        // Step 7: return the scope id and the member/permission totals.
        return output
            .WithData(new HardDeleteScopeCommandOutput
            {
                Id = scope.PublicId,
                UserCount = purge.UserCount,
                GoogleUserCount = purge.GoogleUserCount,
                ApplicationCount = purge.ApplicationCount,
                ScopePermissionCount = scopePermissionCount
            })
            .WithMessage(ScopeMessages.ScopeHardDeletedSuccessfully);
    }
}
