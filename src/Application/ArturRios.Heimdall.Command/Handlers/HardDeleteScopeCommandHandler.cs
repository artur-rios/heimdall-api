using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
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
///     <para>
///         <b>Then under its account's lock</b> (#385). A billed scope's deletion next locks the row of the
///         customer account the scope names under its own lock
///         (<see cref="IInvariantLocks.LockCustomerAccountAsync" />): after the scope's row, as every writer
///         takes the two, and before its first write, so it never waits for the account while holding a row.
///         A holderless account goes with its last scope, and "last" is asked once the scope is gone. Two
///         transactions that each remove one of an account's last two scopes — two hard deletes, or one
///         beside a move (UC-82) or the hard deletion of the other scope's only owner (UC-10) — would
///         otherwise each still see the other's scope, uncommitted, and both keep the account: no holder,
///         no scope, and nothing left to delete it. Under the lock the second asks after the first has
///         committed.
///     </para>
///     <para>
///         <b>Then the invitations, all at once.</b> Before its first write the deletion locks, in ascending id
///         order, every registration invitation and scope owner invitation it will write
///         (<see cref="IScopeCascades.LockInvitationsAsync" />): the scope's, and those its members or
///         applications sent or are named in. A person's hard delete (UC-10) and the anonymisation pass reach
///         the same rows by the person, under no lock of this scope; taken a statement at a time, each side
///         could hold one invitation and wait for the other's.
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

        // Read again under the lock: a hard delete that committed since the read above answers AF-05a, and a move
        // that did (UC-82) bills the scope to another account than the one it was read with.
        var billed = await scopeReader.Query()
            .Where(x => x.Id == scope.Id)
            .Select(x => new { x.CustomerAccountId })
            .FirstOrDefaultAsync(cancellationToken);

        if (billed is null)
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        // The account's row, after the scope's and before anything is written (#385): whether the account is left
        // empty is asked below, and every other writer that empties an account or takes its holder asks or writes
        // under this lock.
        if (billed.CustomerAccountId is { } accountId)
        {
            await locks.LockCustomerAccountAsync(accountId);
        }

        // The invitations the deletion writes, all of them and in id order, before its first write (#260,
        // IScopeCascades): a person's hard delete or anonymisation takes the same rows by the person, under no
        // lock of this scope.
        await scopeCascades.LockInvitationsAsync([scope.Id], [], []);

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

        // A holderless account this was the last scope of goes with it (UC-82), decided under its lock. If its
        // delete fails the scope's is rolled back with it, and answered as the scope's own would be.
        var orphan = await customerCascade.DeleteIfOrphanedAsync(billed.CustomerAccountId);

        if (orphan.Failed)
        {
            return output.WithErrors(orphan.Errors);
        }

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
