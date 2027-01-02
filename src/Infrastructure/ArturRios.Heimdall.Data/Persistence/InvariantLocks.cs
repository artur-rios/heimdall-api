using System.Runtime.CompilerServices;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace ArturRios.Heimdall.Data.Persistence;

/// <summary>
///     <see cref="IInvariantLocks" /> on PostgreSQL: <c>SELECT 1 FROM heimdall.scope WHERE id = ANY(…)
///     ORDER BY id FOR NO KEY UPDATE</c> for the scopes, then <c>pg_advisory_xact_lock</c> on
///     <see cref="SystemAdminSetKey" /> for the System Admin set, both released when the transaction ends.
/// </summary>
/// <remarks>
///     <para>
///         The scope rows are the natural thing to serialise NFR-12 on: every owner change names its
///         scope, and <see cref="ApplicationCredentialSlots" /> already serialises on its parent row the
///         same way. The System Admin set has no row of its own, so it gets an advisory lock: one key for
///         the whole set, since the rule is about the set (#203).
///     </para>
///     <para>
///         <b>Why <c>FOR NO KEY UPDATE</c>, not <c>FOR UPDATE</c>.</b> It conflicts with itself, so the
///         invariant writers serialise on a scope exactly as they would under <c>FOR UPDATE</c>, and with the
///         scope's own update and delete (UC-04, UC-05). It does not conflict with the <c>FOR KEY SHARE</c> an
///         insert of a row referencing the scope takes — an owner, a member, an application, a pending
///         registration — so those inserts are not held up by a scope's invariant writers, and no cycle can form
///         between such an insert, a writer holding the scope and a writer waiting on the inserted row.
///     </para>
///     <para>
///         That is also why the key-share lock is not enough to keep a new <c>User</c> and the scope's deletion
///         apart (#384): the insert of the membership passes a deletion that holds this lock and has already
///         read the scope's members. The requests that create a <c>User</c> therefore take this lock themselves,
///         first in their transaction and before they hold any row, so they wait here holding nothing another
///         holder of the scope asks for. The sign-up that creates a Google User does the same (#391): its insert
///         names the scope by a foreign key, and passes the deletion for the same reason.
///     </para>
///     <para>
///         The runtime login (NFR-29) holds <c>UPDATE</c> on <c>heimdall.scope</c>, which is what
///         <c>FOR NO KEY UPDATE</c> needs, and may call <c>pg_advisory_xact_lock</c>: PUBLIC keeps the
///         <c>EXECUTE</c> it has on <c>pg_catalog</c>'s functions, which <c>runtime-grants.sql</c> never
///         revokes. So neither lock needs a grant the login lacks.
///     </para>
/// </remarks>
public sealed class InvariantLocks(AppDbContext context) : IInvariantLocks
{
    /// <summary>
    ///     The advisory lock key of the System Admin set (NFR-32): <c>"HEIMSYSA"</c> in ASCII, so it is
    ///     recognisable in <c>pg_locks</c>. Nothing else takes a one-key advisory lock in this database; the
    ///     two-key ones, a key space apart, are the locks of persons' verification links
    ///     (<see cref="AtomicWrites.VerificationLinksLockClass" />, #428).
    /// </summary>
    public const long SystemAdminSetKey = 0x4845494D53595341;

    /// <summary>
    ///     The locks each open transaction holds, kept on the transaction itself, so every instance over the same
    ///     context sees them — a handler's and a service's alike — and they go with the transaction.
    /// </summary>
    private static readonly ConditionalWeakTable<IDbContextTransaction, HeldLocks> s_heldByTransaction = [];

    public async Task LockAsync(IReadOnlyCollection<long> scopeIds, bool systemAdmins = false)
    {
        EnsureTransaction();

        // Taken from here on, whatever is named: what tells a scope committed after the locks from a caller that
        // took none (TookScopeLocks).
        Held()!.ScopesTaken = true;

        // The order IInvariantLocks documents: the scope rows, in id order and in one statement, and then
        // the System Admin set.
        if (scopeIds.Count > 0)
        {
            // The table name comes from the model, never from input, so building it into the SQL is safe;
            // the ids stay a parameter.
            var scopeTable = context.Model.FindEntityType(typeof(Scope))!.GetSchemaQualifiedTableName();
            var ids = scopeIds.Distinct().Order().ToArray();

            var sql = $"SELECT 1 FROM {scopeTable} WHERE id = ANY({{0}}) ORDER BY id FOR NO KEY UPDATE";
            await context.Database.ExecuteSqlRawAsync(sql, ids);
            Held()!.Scopes.UnionWith(ids);
        }

        if (systemAdmins)
        {
            await context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", SystemAdminSetKey);
        }
    }

    /// <remarks>
    ///     <c>FOR UPDATE</c>, as <see cref="BillingEventLedger" /> takes it, so the pass and the webhook serialise on
    ///     the account. The runtime login holds <c>UPDATE</c> on the table, which is what the lock needs.
    /// </remarks>
    public async Task LockCustomerAccountAsync(long customerAccountId)
    {
        EnsureTransaction();

        // The table and column names come from the model, never from input; the id stays a parameter.
        var accountType = context.Model.FindEntityType(typeof(CustomerAccount))!;
        var table = accountType.GetSchemaQualifiedTableName();
        var id = accountType.FindProperty(nameof(CustomerAccount.Id))!.GetColumnName();

        var sql = $"SELECT 1 FROM {table} WHERE {id} = {{0}} FOR UPDATE";
        await context.Database.ExecuteSqlRawAsync(sql, customerAccountId);
        Held()!.Accounts.Add(customerAccountId);
    }

    public async Task LockCustomerAccountsAsync(IReadOnlyCollection<long> customerAccountIds)
    {
        EnsureTransaction();

        // Taken from here on, and when there is none to take too: the caller has read which accounts it will write.
        // What tells an account committed after the locks from a caller that took none (TookCustomerAccountLocks).
        Held()!.AccountsTaken = true;

        foreach (var customerAccountId in customerAccountIds.Distinct().Order())
        {
            await LockCustomerAccountAsync(customerAccountId);
        }
    }

    public bool HoldsScopeLock(long scopeId) => Held()?.Scopes.Contains(scopeId) ?? false;

    public bool HoldsCustomerAccountLock(long customerAccountId) =>
        Held()?.Accounts.Contains(customerAccountId) ?? false;

    public bool TookScopeLocks => Held()?.ScopesTaken ?? false;

    public bool TookCustomerAccountLocks => Held()?.AccountsTaken ?? false;

    /// <summary>
    ///     The locks the open transaction holds; <c>null</c> with none open. One context can run several transactions
    ///     in turn (the anonymisation pass runs one a person), and each starts with none.
    /// </summary>
    private HeldLocks? Held() => context.Database.CurrentTransaction is { } transaction
        ? s_heldByTransaction.GetValue(transaction, _ => new HeldLocks())
        : null;

    private sealed class HeldLocks
    {
        public HashSet<long> Accounts { get; } = [];

        /// <summary>
        ///     Whether <see cref="LockCustomerAccountsAsync" /> ran in the transaction, which it may have with no
        ///     account to lock.
        /// </summary>
        public bool AccountsTaken { get; set; }

        public HashSet<long> Scopes { get; } = [];

        /// <summary>Whether <see cref="LockAsync" /> ran in the transaction, which it may have with no scope to lock.</summary>
        public bool ScopesTaken { get; set; }
    }

    private void EnsureTransaction()
    {
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "An invariant lock is taken inside the command's transaction; outside one it ends with its statement.");
        }
    }
}
