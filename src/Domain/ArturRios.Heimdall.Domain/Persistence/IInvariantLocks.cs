namespace ArturRios.Heimdall.Domain.Persistence;

/// <summary>
///     The locks that make a guard and the write it permits one step: NFR-12's "a scope keeps an active
///     owner" (#202) and NFR-32's "the system keeps an active System Admin" (#203). Taken inside the
///     handler's <see cref="IWriteTransactions" /> transaction and held until it commits or rolls back.
/// </summary>
/// <remarks>
///     <para>
///         <b>Why.</b> Each guard reads who else is left and then writes. Two requests taking out the two
///         owners of one scope, or the two System Admins, each read the other still there, both write, and
///         nobody is left. A writer that holds the lock before it reads makes the second request wait until
///         the first has committed, and then read what the first wrote.
///     </para>
///     <para>
///         <b>A scope's deletion and a new member</b> (#384). The same lock makes a scope's deletion and the
///         creation of a <c>User</c> in it one after the other. A deletion acts on the members it finds (UC-04,
///         UC-05), and <c>PERSON.scope_id</c> is no foreign key, so a person inserted beside it was left naming a
///         scope that no longer exists, or live in a deleted one. The requests that create a <c>User</c> — UC-06
///         path a, UC-47's confirmation, UC-68 — take the scope's lock first in their transaction and read the
///         scope again under it. So does the first sign-in through Google, which creates a Google User (UC-25,
///         #391): beside a hard delete it was removed with the scope by its foreign key, with no tombstone
///         (NFR-21), and beside a logical one it stayed live. A sign-in that creates nobody takes no lock.
///     </para>
///     <para>
///         <b>A person's deletion and a new account</b> (#411). Every deletion of a person (UC-09, UC-10), and
///         every suspension for erasure (UC-42 and the anonymisation pass's retry), takes the System Admin set's
///         lock whatever the person's role, since the role is only known under it, and then reads which customer
///         accounts the person holds. The opening of an account for a Scope Admin (UC-80) takes the same lock,
///         first in its transaction and holding nothing, and reads the person again under it. So the two run one
///         after the other: the deletion finds the account and locks it with the others, or the opening finds the
///         person deleted or gone. Without it an account inserted beside the deletion was left in force to a
///         person logically deleted, or with no holder and no scope once they were hard-deleted.
///     </para>
///     <para>
///         <b>The lock order, for every command.</b> Scope rows first — in ascending id order, in one
///         statement — and then the System Admin set. A command takes its locks once, before its guards
///         read, through one <see cref="LockAsync" /> call that takes them in that order, and never again in
///         the same transaction. So no two transactions can each hold a lock the other is waiting for: there
///         is no cycle, and so no deadlock.
///     </para>
///     <para>
///         <b>After these locks, the rows.</b> The row locks a command's own writes take have one order too,
///         dependents before the row they reference, ending with a scope's own row when it is deleted. It is
///         written down at <see cref="IScopeCascades" /> (#260).
///     </para>
/// </remarks>
public interface IInvariantLocks
{
    /// <summary>
    ///     Locks the rows of <paramref name="scopeIds" /> (<c>SELECT … ORDER BY id FOR NO KEY UPDATE</c>), then, when
    ///     <paramref name="systemAdmins" /> is set, the System Admin set, waiting for any transaction holding
    ///     either.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     No transaction is open: the lock would end with the statement.
    /// </exception>
    Task LockAsync(IReadOnlyCollection<long> scopeIds, bool systemAdmins = false);

    /// <summary>
    ///     Locks the customer account's row (<c>SELECT … FOR UPDATE</c>), waiting for any transaction holding it — the
    ///     provider's webhook (UC-79) takes the same lock — so the billing pass reads the account again and writes its
    ///     change as one step (FR-BI-21). Taken after any scope locks of the same transaction, never before: scope rows
    ///     first, then accounts, the order UC-05 and the pass's deletion take them. A grant and its end (UC-80), a
    ///     holder's suspension (UC-09, UC-42) and a billed scope's hard delete (UC-05, which deletes the holderless
    ///     account it empties, #385) take it on the one account they write; a writer of more than one — a scope's move (UC-82),
    ///     a holder's hard deletion or anonymisation (UC-10), which also deletes the holderless accounts it empties —
    ///     takes them all in ascending id order before writing any, so no two transactions wait on each other's
    ///     account. A customer's creation of a scope (UC-01, #393) takes its one account's lock first and holds
    ///     no scope's: the scope it then inserts is a row no other transaction can ask for, so it stands in nobody's
    ///     way to an account, and it reads the account, its holder and the plan's count under the lock.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     No transaction is open: the lock would end with the statement.
    /// </exception>
    Task LockCustomerAccountAsync(long customerAccountId);

    /// <summary>
    ///     Locks the rows of <paramref name="customerAccountIds" />, each as <see cref="LockCustomerAccountAsync" />
    ///     does and in ascending id order, the order every writer of more than one account takes them in; a row the
    ///     transaction already holds is taken again at no wait. For a writer that reads which accounts it will write
    ///     and locks them all before it writes any, a holder's deletion: the transaction has then taken its account
    ///     locks (<see cref="TookCustomerAccountLocks" />), which it has when it found none to take too.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     No transaction is open: the locks would end with their statements.
    /// </exception>
    Task LockCustomerAccountsAsync(IReadOnlyCollection<long> customerAccountIds);

    /// <summary>
    ///     Whether the open transaction holds scope <paramref name="scopeId" />'s lock, taken by <see cref="LockAsync" />.
    ///     A writer that must not touch a scope it didn't lock asks this rather than lock it late, out of order.
    /// </summary>
    bool HoldsScopeLock(long scopeId);

    /// <summary>
    ///     Whether the open transaction holds customer account <paramref name="customerAccountId" />'s lock, taken by
    ///     <see cref="LockCustomerAccountAsync" /> or <see cref="LockCustomerAccountsAsync" />.
    /// </summary>
    bool HoldsCustomerAccountLock(long customerAccountId);

    /// <summary>
    ///     Whether the open transaction has taken its scope locks: <see cref="LockAsync" /> ran in it, whatever it
    ///     named, no scope at all included. A writer that finds a scope it must write and doesn't hold tells by this
    ///     what it has met (#402). With the locks taken, the scope was not among those read for them: another
    ///     transaction committed it since, a race, which the same request sent again no longer meets. With none
    ///     taken, the caller never locked: a mistake in the code, which no retry mends.
    /// </summary>
    bool TookScopeLocks { get; }

    /// <summary>
    ///     Whether the open transaction has taken its customer account locks: <see cref="LockCustomerAccountsAsync" />
    ///     ran in it, whatever it named, no account at all included. What <see cref="TookScopeLocks" /> is to a
    ///     scope, for an account the writer must write and doesn't hold. A single
    ///     <see cref="LockCustomerAccountAsync" /> doesn't count: it locks the one account its caller names, and
    ///     says nothing of the others the transaction may come to write.
    /// </summary>
    bool TookCustomerAccountLocks { get; }
}
