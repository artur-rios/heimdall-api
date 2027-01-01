using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     A person about to be taken out — deleted (UC-09, UC-10) or suspended for erasure (UC-42 and the
///     anonymisation pass's retry) — as they stand once the invariant locks are held: their role, whether they
///     are deleted, and the scopes they own. What <see cref="LastScopeOwnerGuard" /> and
///     <see cref="LastSystemAdminGuard" /> decide on.
/// </summary>
/// <remarks>
///     <para>
///         <b>Read under the locks, not before them</b> (#202, #203). A copy read before the transaction can
///         be stale by the time the guards ask: a scope the person owned may have been hard-deleted, so its row
///         is gone from the lock and the guard would refuse for a scope that no longer exists; or the person may
///         have been promoted to System Admin, and a role read before the lock would skip NFR-32's guard.
///     </para>
///     <para>
///         <b>The System Admin set is locked for every one of them.</b> Which persons are administrators is
///         only known under the lock, so the lock cannot be chosen by the role: a User or Scope Admin promoted
///         while being deleted would otherwise be deleted as an administrator with no lock held. These writers
///         are administrative and rare, so serialising them on one key costs nothing that matters.
///     </para>
///     <para>
///         <b>It is also what keeps a new account and the person's deletion apart</b> (#411). The deletion reads
///         which accounts the person holds once it holds these locks, and locks those. The opening of an account
///         for a Scope Admin (UC-80) takes the set's lock first in its own transaction and reads the person under
///         it, so it commits its account before the deletion reads, or finds the person deleted or gone. A scope
///         lock could not do that: a Scope Admin may own no scope.
///     </para>
///     <para>
///         <b>An ownership gained after the locks</b> — a scope created naming the person (UC-01), an owner
///         added (UC-21, UC-23) — is not locked: the writers that add owners take no lock of the person's, since
///         adding one can never leave a scope ownerless on its own. The System Requirements record that residual.
///         Where it would matter, the cascade refuses it: a billed scope the deletion didn't lock, or an account,
///         stops the deletion before it writes either, and the transaction rolls back
///         (<see cref="ICustomerScopeCascade" />). A customer's own creation of a scope is the one such writer the
///         deletion is sure to meet: it holds the account's row (#393), which the deletion asks for only after the
///         scope locks, the order every writer takes them in, so the deletion has already read which scopes to
///         lock when it starts to wait, and finds the new one when the creation commits. A request is then
///         answered 503, "temporarily unavailable", as a deadlock's victim is (NFR-33, #402), and the same request
///         sent again reads the new scope before it locks; a scheduled pass logs the step and takes the person
///         again on its next run. Nothing retries inside the API.
///     </para>
/// </remarks>
/// <param name="RoleId">The person's role under the locks.</param>
/// <param name="IsDeleted">Whether the person is logically deleted under the locks.</param>
/// <param name="OwnedScopeIds">The scopes the person owns under the locks.</param>
public sealed record LockedPerson(long RoleId, bool IsDeleted, IReadOnlyCollection<long> OwnedScopeIds)
{
    /// <summary>Whether the person is a System Admin NFR-32 protects: one not yet deleted.</summary>
    public bool IsLiveSystemAdmin => RoleId == (long)Roles.SystemAdmin && !IsDeleted;

    /// <summary>
    ///     Locks the scopes the person <paramref name="personId" /> owns, then the System Admin set — in the one
    ///     <see cref="IInvariantLocks.LockAsync" /> call the lock order asks for, in the caller's transaction —
    ///     and reads the person again under them. <c>null</c> when the person is gone.
    /// </summary>
    public static async Task<LockedPerson?> LockAsync(
        IInvariantLocks locks, IAsyncReadOnlyRepository<Person, long> personReader, long personId)
    {
        var scopeIds = await personReader.Query()
            .Where(person => person.Id == personId)
            .SelectMany(person => person.ScopeOwnerships.Select(ownership => ownership.ScopeId))
            .ToListAsync();

        await locks.LockAsync(scopeIds, systemAdmins: true);

        // A projection, so the values are the database's as they stand now rather than a tracked copy's.
        // The ownerships are those the person still holds: a scope deleted since the read above is gone
        // from them, as it is from the lock.
        var current = await personReader.Query()
            .Where(person => person.Id == personId)
            .Select(person => new
            {
                person.RoleId,
                person.IsDeleted,
                OwnedScopeIds = person.ScopeOwnerships.Select(ownership => ownership.ScopeId).ToList()
            })
            .FirstOrDefaultAsync();

        return current is null ? null : new LockedPerson(current.RoleId, current.IsDeleted, current.OwnedScopeIds);
    }
}
