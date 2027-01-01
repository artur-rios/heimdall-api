using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     A scope a <c>User</c> or a Google User is about to be created in, as it stands once its lock is held: whether
///     it is still there and not logically deleted. What an administrator's creation (UC-06 path a), a pending
///     registration's confirmation (UC-47) and a registration by invitation (UC-68) decide on before they insert the
///     person, and a first sign-in through Google (UC-25) before it inserts the Google User.
/// </summary>
/// <remarks>
///     <para>
///         <b>Why a creation locks the scope</b> (#384). A scope's deletion acts on the members it finds: the
///         hard delete (UC-05) reads their ids and removes those, the logical one (UC-04) marks the rows that are
///         there. A person inserted after that and before the deletion commits is not among them.
///         <c>PERSON.scope_id</c> is no foreign key and the scope's own delete takes only the <c>SCOPE_USER</c>
///         row, so a hard delete left that person naming a scope that no longer exists, and a logical one left
///         them live in a deleted scope. Every deletion of a scope holds its lock from the start
///         (<see cref="IInvariantLocks" />), so a creation that takes it too runs wholly before the deletion,
///         which then finds the person, or wholly after it, when the read below finds the scope gone or deleted.
///     </para>
///     <para>
///         <b>A Google User too</b> (#391). <c>GOOGLE_USER.scope_id</c> is a foreign key that cascades, so a hard
///         delete leaves no Google User behind, but it tombstones only the ones it read (NFR-21): one inserted
///         beside it went with the scope and left no tombstone, its creator already answered a token. A logical
///         delete left it live in the deleted scope. The sign-up that creates one takes the same lock, the same way.
///     </para>
///     <para>
///         <b>Where the lock goes.</b> First in the creation's transaction, before any row: before a pending
///         registration is claimed and before an invitation's row is locked, which is the order a hard delete
///         takes them in (<see cref="IScopeCascades" />, #260). A creation holds one scope and waits for no other,
///         so it adds no cycle to that order. The transaction is opened after the password is hashed, so the
///         lock never waits on Argon2.
///     </para>
/// </remarks>
public static class LockedScope
{
    /// <summary>
    ///     Locks the scope's row (<see cref="IInvariantLocks.LockAsync" />), in the caller's transaction, and reads
    ///     it again under the lock. <c>false</c> when the scope is gone or logically deleted.
    /// </summary>
    public static async Task<bool> LockLiveAsync(
        IInvariantLocks locks, IAsyncReadOnlyRepository<Scope, long> scopeReader, long scopeId,
        CancellationToken cancellationToken = default)
    {
        await locks.LockAsync([scopeId]);

        return await IsLiveAsync(scopeReader, scopeId, cancellationToken);
    }

    /// <summary>
    ///     Whether the scope is there and not logically deleted, asked of the database rather than read off a
    ///     tracked copy, which keeps the values it was read with. For a caller whose transaction already holds the
    ///     scope's lock: a redemption's (<see cref="IInvitationRedemption.RedeemAsync" />).
    /// </summary>
    public static Task<bool> IsLiveAsync(
        IAsyncReadOnlyRepository<Scope, long> scopeReader, long scopeId, CancellationToken cancellationToken = default) =>
        scopeReader.Query().AnyAsync(scope => scope.Id == scopeId && !scope.IsDeleted, cancellationToken);
}
