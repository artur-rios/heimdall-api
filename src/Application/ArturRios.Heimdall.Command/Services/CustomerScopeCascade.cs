using System.Linq.Expressions;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Services;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     The cascade of a person's deletion to the billed scopes they alone own (the owner's ruling, 2026-12-04):
///     deleted with them, where an unbilled scope they alone own still refuses the deletion (NFR-12). Every
///     method runs inside the caller's transaction, under the locks of the person's scopes
///     (<see cref="LockedPerson.LockAsync" />), so "alone" is still true when it is acted on. The person's own
///     account is then written under its row lock (<see cref="IInvariantLocks.LockCustomerAccountAsync" />), taken
///     after the scope locks, the order the billing pass takes them, and read again under it, so the write keeps what
///     the provider's webhook, a grant or the pass committed while it waited.
/// </summary>
/// <remarks>
///     <b>A write that fails is answered, not thrown.</b> The cascade saves through repositories, which return a
///     failure as its caller-safe error (a deadlock's victim or a lost connection as "temporarily unavailable", a
///     conflict as one). <see cref="SuspendAsync" />, <see cref="FinishAsync" /> and
///     <see cref="DeleteIfOrphanedAsync" /> stop at the first such write and hand its errors back
///     (<see cref="CustomerCascadeResult" />), as <see cref="ScopePurge" /> does: a request's handler returns them,
///     so the request gets the status <c>DataAccessMessageMap</c> gives the failure, as for a write of its own, and
///     a scheduled pass throws them (<see cref="CustomerCascadeResult.ThrowIfFailed" />). Either way the caller
///     leaves its transaction uncommitted, and nothing is kept. Thrown as an exception of the error's text alone,
///     as they were, a request was answered 500 for a failure it could simply send again.
///     <para>
///         <b>A row committed after the locks is answered too</b> (#402). The deletion locks the scopes it read
///         (<see cref="LockedPerson.LockAsync" />) and then the accounts it read
///         (<see cref="SubscriptionBlocksUnderLockAsync" />), and writes only those. A billed scope the person
///         came to own alone since, which their own creation of one (UC-01) commits while the deletion waits for
///         it on the account's row, or an account of theirs committed since, is not among them: writing it
///         unlocked, or locking it now and out of order, is what the locks are there to rule out. No request
///         commits such an account any more: the opening of one (UC-80) takes the System Admin set's lock, which
///         the deletion holds from before it reads the person's accounts, and waits for it (#411). The account is
///         still checked as the scopes are, for a writer that does not.
///         <see cref="SuspendAsync" /> and <see cref="FinishAsync" /> write nothing then and answer
///         <see cref="CustomerCascadeResult.Raced" />, the data store's "temporarily unavailable" error: the
///         request is answered 503, as a deadlock's victim is (NFR-33), its transaction rolled back, and the same
///         request sent again reads the row before it locks. It was thrown, and answered 500. The handler that
///         answers it says so for the request's log line (<see cref="CustomerCascadeResult.ExplainRace" />, #426):
///         the answer is an outage's, and the line would otherwise read as one.
///     </para>
///     <para>
///         <b>What is still thrown is a mistake in the code</b>, which no retry mends: a write in a transaction
///         that never took the locks of its kind. The two are told apart by what the transaction did, not by
///         what is missing: with <see cref="IInvariantLocks.TookScopeLocks" /> a scope not held is one committed
///         after the locks, and without it the caller never locked; <see cref="IInvariantLocks.TookCustomerAccountLocks" />
///         says the same of an account, and of whether the guard ran. <see cref="DeleteIfOrphanedAsync" /> is
///         given the one account its caller locked, so an account not held there is always the caller's mistake.
///     </para>
/// </remarks>
public interface ICustomerScopeCascade
{
    /// <summary>
    ///     Whether the person's customer account has a subscription, which refuses UC-09, UC-10 and UC-42, and
    ///     which the anonymisation pass skips (FR-BI-18).
    /// </summary>
    Task<bool> SubscriptionBlocksAsync(long personId, CancellationToken cancellationToken = default);

    /// <summary>
    ///     The persons <see cref="SubscriptionBlocksAsync" /> answers <c>true</c> for, as a query predicate, so the
    ///     anonymisation pass leaves them out of its selection by the same test.
    /// </summary>
    Expression<Func<Person, bool>> SubscriptionHolders { get; }

    /// <summary>
    ///     The deletion's guard (FR-BI-18), decided under the account's lock: locks the accounts the deletion will
    ///     write — the person's own, and with <paramref name="permanent" /> (UC-10, the erasure's completion) those its purge may leave empty —
    ///     in ascending id order, after the caller's scope locks, then asks <see cref="SubscriptionBlocksAsync" /> of
    ///     the account as it stands under the lock. A checkout the provider completed while the deletion waited
    ///     refuses it, as one completed before would. Runs inside the caller's transaction.
    /// </summary>
    Task<bool> SubscriptionBlocksUnderLockAsync(
        long personId, bool permanent, CancellationToken cancellationToken = default);

    /// <summary>
    ///     UC-09 and UC-42's suspension: soft-deletes the live billed scopes the person alone owns, through UC-04's
    ///     cascade, then leaves the person's own account without a plan or grant, so the scopes others still own
    ///     take no new users.
    /// </summary>
    /// <returns>
    ///     The errors of the write that stopped it, the race's (<see cref="CustomerCascadeResult.Raced" />) when a
    ///     scope or an account to write was committed after the caller's locks, or none: the caller commits only then.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The open transaction never took the scope locks, or never ran the guard
    ///     (<see cref="SubscriptionBlocksUnderLockAsync" />), and there is a scope or an account to write.
    /// </exception>
    Task<CustomerCascadeResult> SuspendAsync(long personId, DateTime now);

    /// <summary>
    ///     Before the first write of a transaction that calls <see cref="FinishAsync" />, after its locks: locks the
    ///     invitations that call will write, those of the billed scopes the person alone owns, in ascending id order
    ///     (<see cref="IScopeCascades.LockInvitationsAsync" />). With <paramref name="deletingThePerson" /> (UC-10)
    ///     the invitations the person's own hard delete writes are locked in the same statements, so the
    ///     transaction takes every invitation it writes at once. The erasure's completion leaves it unset: it
    ///     forgets the person's invitations later, in a transaction of their own.
    /// </summary>
    Task LockInvitationsAsync(long personId, bool deletingThePerson);

    /// <summary>
    ///     UC-10 and the erasure's completion: hard-deletes the billed scopes the person alone owns, live or
    ///     soft-deleted, through UC-05's purge; then the person's own account is deleted if no scope is billed to it,
    ///     or else left holderless, its scopes frozen until a System Admin moves them (UC-82).
    /// </summary>
    /// <returns>
    ///     The errors of the write that stopped it, the race's (<see cref="CustomerCascadeResult.Raced" />) when a
    ///     scope or an account to write was committed after the caller's locks, or none: the caller commits only then.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The open transaction never took the scope locks, or never ran the guard
    ///     (<see cref="SubscriptionBlocksUnderLockAsync" />), and there is a scope or an account to write.
    /// </exception>
    Task<CustomerCascadeResult> FinishAsync(long personId, DateTime now);

    /// <summary>
    ///     Deletes a holderless account no scope is billed to any more. The caller holds the account's row lock
    ///     (<see cref="IInvariantLocks.LockCustomerAccountAsync" />) and has removed its own scope from the account
    ///     in the same transaction: every writer that empties an account asks this under that lock, so the one that
    ///     removes the last scope sees the others' committed and deletes the account (#385). Without the lock two
    ///     of them each see the other's scope still there, and the account is left with no holder and no scope.
    /// </summary>
    /// <returns>The errors of the account's delete if it failed, or none: the caller commits only then.</returns>
    /// <exception cref="InvalidOperationException">
    ///     The open transaction doesn't hold the account's lock. The caller's transaction rolls back.
    /// </exception>
    Task<CustomerCascadeResult> DeleteIfOrphanedAsync(long? customerAccountId);

    /// <summary>
    ///     The billing pass's deletion (FR-BI-23, ruling 7): locks every scope billed to the account, live or logically
    ///     deleted (<see cref="IInvariantLocks.LockAsync" />), reads the list again under the locks, and hard-deletes
    ///     each scope on it through UC-05's purge (<see cref="ScopePurge" />), co-owned ones included. Runs inside the
    ///     caller's transaction, before the caller locks the account's row: scope rows first, the order UC-05 takes
    ///     them. Stops at the first purge that fails, and answers its errors: the caller rolls back.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     A scope was billed to the account after the list was read and before the locks were taken: the locks,
    ///     taken once, don't cover it. The caller rolls back, and the next run retries.
    /// </exception>
    Task<ScopePurgeTotals> PurgeBilledScopesAsync(long customerAccountId);
}

/// <summary>
///     What <see cref="ICustomerScopeCascade.PurgeBilledScopesAsync" /> deleted, the public ids of the scopes among it, or
///     the errors that stopped it.
/// </summary>
public sealed record ScopePurgeTotals(
    int Scopes, int Users, int GoogleUsers, int Applications, IReadOnlyList<string> Errors)
{
    /// <summary>The <c>PublicId</c> of each scope deleted.</summary>
    public IReadOnlyList<Guid> ScopeIds { get; init; } = [];
}

/// <summary>
///     How a write of <see cref="ICustomerScopeCascade" /> ended: the errors of the repository write that stopped
///     it, the error of a row committed after the caller's locks (<see cref="Raced" />), or none when everything
///     was written. On errors the caller must not commit.
/// </summary>
public sealed record CustomerCascadeResult(IReadOnlyList<string> Errors)
{
    /// <summary>Everything was written.</summary>
    public static CustomerCascadeResult Done { get; } = new([]);

    /// <summary>
    ///     Nothing was written: a scope or an account the deletion must write was committed after it took its locks
    ///     (#402). Its error is <see cref="RelationalErrors.TransientMessage" />, which <c>DataAccessMessageMap</c>
    ///     answers 503: what a deadlock's victim is told (NFR-33), and as true here, since the transaction is rolled
    ///     back and the same request sent again is decided anew.
    /// </summary>
    /// <param name="found">
    ///     What was found unlocked, for <see cref="ThrowIfFailed" /> and so for a pass's log. Never for an answer: it
    ///     names rows by their ids.
    /// </param>
    /// <param name="scopes">How many scopes were found unlocked.</param>
    /// <param name="accounts">How many customer accounts were found unlocked.</param>
    public static CustomerCascadeResult Raced(string found, int scopes, int accounts) =>
        new([RelationalErrors.TransientMessage]) { Race = found, RaceKinds = Kinds(scopes, accounts) };

    /// <summary>What a <see cref="Raced" /> result found unlocked; <c>null</c> for any other.</summary>
    public string? Race { get; private init; }

    /// <summary>
    ///     The kinds of row a <see cref="Raced" /> result found unlocked, "a scope", "customer accounts" or both,
    ///     with no id and no count; <c>null</c> for any other.
    /// </summary>
    private string? RaceKinds { get; init; }

    /// <summary>
    ///     For a caller that answers a request, before it returns <see cref="Errors" />: says on the request's log
    ///     line that the deletion met a row committed after its locks, and of which kind (#426). The race is
    ///     answered as a database that could not take the write just then is, and without this its line reads as
    ///     one: an operator could not tell a lost race, which a retry mends, from an outage. Only the kind is
    ///     said, never which row: the line names nothing of the caller or the rows (NFR-22, NFR-33). Says nothing
    ///     for a result that is not a race: a write that failed is what its errors say it is.
    /// </summary>
    public void ExplainRace(IServerErrorExplainer log)
    {
        if (RaceKinds is not null)
        {
            log.Explain($"the deletion met {RaceKinds} of the person's committed after it took its locks");
        }
    }

    public bool Failed => Errors.Count > 0;

    /// <summary>
    ///     For a caller that answers nobody, a scheduled pass: throws the errors, or what a race found, so the
    ///     pass's transaction rolls back and the pass handles the step as it does any that throws.
    /// </summary>
    /// <exception cref="WriteFailedException">
    ///     The result failed. It carries <see cref="Errors" /> as they are (#425); its message is what a race
    ///     found, or else the errors, for the pass's log.
    /// </exception>
    public void ThrowIfFailed()
    {
        if (Failed)
        {
            throw new WriteFailedException(Race ?? string.Join(" | ", Errors), Errors);
        }
    }

    private static string Kinds(int scopes, int accounts)
    {
        string?[] kinds =
        [
            scopes switch { 0 => null, 1 => "a scope", _ => "scopes" },
            accounts switch { 0 => null, 1 => "a customer account", _ => "customer accounts" }
        ];

        return string.Join(" and ", kinds.OfType<string>());
    }
}

public class CustomerScopeCascade(
    DeletionImpactReader impacts,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncRepository<Scope, long> scopeWriter,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
    IAsyncReadOnlyRepository<Application, long> applicationReader,
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    IAsyncRepository<CustomerAccount, long> accountWriter,
    IAtomicWrites atomicWrites,
    IScopeCascades scopeCascades,
    IErasedSubjects erasedSubjects,
    IInvariantLocks locks) : ICustomerScopeCascade
{
    public Task<bool> SubscriptionBlocksAsync(long personId, CancellationToken cancellationToken = default) =>
        impacts.SubscriptionBlocksAsync(personId, cancellationToken);

    public Expression<Func<Person, bool>> SubscriptionHolders => impacts.SubscriptionHolders;

    public async Task<bool> SubscriptionBlocksUnderLockAsync(
        long personId, bool permanent, CancellationToken cancellationToken = default)
    {
        var accountIds = new List<long>();

        if (await AccountIdOfAsync(personId) is { } own)
        {
            accountIds.Add(own);
        }

        if (permanent)
        {
            var scopeIds = await impacts.SoleBilledScopeIdsAsync(personId, includeDeleted: true, cancellationToken);
            accountIds.AddRange(await scopeReader.Query()
                .Where(scope => scopeIds.Contains(scope.Id) && scope.CustomerAccountId != null)
                .Select(scope => scope.CustomerAccountId!.Value)
                .ToListAsync(cancellationToken));
        }

        // In ascending id order, and taken even when there is none: the transaction has read which accounts it will
        // write, so one it finds later was committed since (RequireHeld).
        await locks.LockCustomerAccountsAsync(accountIds);

        // A query, not a tracked copy: the account as the last writer under the lock committed it.
        return await impacts.SubscriptionBlocksAsync(personId, cancellationToken);
    }

    public async Task<CustomerCascadeResult> SuspendAsync(long personId, DateTime now)
    {
        var scopeIds = await impacts.SoleBilledScopeIdsAsync(personId, includeDeleted: false);
        var ownId = await AccountIdOfAsync(personId);

        if (RequireHeld(scopeIds, ownId is { } own ? [own] : []) is { } raced)
        {
            return raced;
        }

        foreach (var scope in await ScopesAsync(scopeIds))
        {
            // UC-04 steps 3-4: the scope, then its members, at one time.
            await atomicWrites.TryMarkScopeDeletedAsync(scope, now);
            await scopeCascades.MarkMembersDeletedAsync(scope.Id, now);
        }

        if (ownId is not null && await LockedAccountAsync(ownId.Value, personId) is { } account)
        {
            return await WithoutPlanAsync(account, now, holderless: false);
        }

        return CustomerCascadeResult.Done;
    }

    public async Task LockInvitationsAsync(long personId, bool deletingThePerson)
    {
        // The scopes FinishAsync will purge. One the person comes to own alone after this stops it there, since
        // its lock is not held either (RequireHeld); one they stop owning alone is locked here for nothing.
        var scopeIds = await impacts.SoleBilledScopeIdsAsync(personId, includeDeleted: true);

        await scopeCascades.LockInvitationsAsync(scopeIds, deletingThePerson ? [personId] : [], []);
    }

    public async Task<CustomerCascadeResult> FinishAsync(long personId, DateTime now)
    {
        var scopes = await ScopesAsync(await impacts.SoleBilledScopeIdsAsync(personId, includeDeleted: true));

        // Every account written below — the person's, and those the purged scopes were billed to, which go if left
        // empty and holderless — must be one the guard locked, in ascending id order, before anything is deleted.
        var ownId = await AccountIdOfAsync(personId);
        var othersIds = scopes.Select(scope => scope.CustomerAccountId).OfType<long>().Distinct().ToList();

        if (RequireHeld([.. scopes.Select(scope => scope.Id)], ownId is { } own ? [.. othersIds, own] : othersIds) is { } raced)
        {
            return raced;
        }

        foreach (var scope in scopes)
        {
            var purge = await ScopePurge.PurgeAsync(
                scope, scopeWriter, personReader, googleUserReader, applicationReader, erasedSubjects, scopeCascades);

            if (purge.Errors.Count > 0)
            {
                return new CustomerCascadeResult(purge.Errors);
            }
        }

        if (ownId is not null && await LockedAccountAsync(ownId.Value, personId) is { } account)
        {
            var ended = await WithoutPlanAsync(account, now, holderless: true);

            if (ended.Failed)
            {
                return ended;
            }

            var deleted = await DeleteIfOrphanedAsync(account.Id);

            if (deleted.Failed)
            {
                return deleted;
            }
        }

        // An account of somebody else's, already holderless, whose last scope this person kept alive.
        foreach (var accountId in othersIds)
        {
            var deleted = await DeleteIfOrphanedAsync(accountId);

            if (deleted.Failed)
            {
                return deleted;
            }
        }

        return CustomerCascadeResult.Done;
    }

    public async Task<CustomerCascadeResult> DeleteIfOrphanedAsync(long? customerAccountId)
    {
        if (customerAccountId is not { } id)
        {
            return CustomerCascadeResult.Done;
        }

        // Asked without the lock, "no scope left" can be answered wrongly by two transactions at once (#385).
        if (!locks.HoldsCustomerAccountLock(id))
        {
            throw new InvalidOperationException(
                $"Customer account {id} would be checked for scopes and deleted without its row lock.");
        }

        if (await scopeReader.Query().AnyAsync(scope => scope.CustomerAccountId == id))
        {
            return CustomerCascadeResult.Done;
        }

        if (await accountReader.Query().FirstOrDefaultAsync(x => x.Id == id && x.PersonId == null) is { } account)
        {
            var deletion = await accountWriter.DeleteAsync(account);

            if (!deletion.Success)
            {
                return new CustomerCascadeResult([.. deletion.Errors]);
            }
        }

        return CustomerCascadeResult.Done;
    }

    public async Task<ScopePurgeTotals> PurgeBilledScopesAsync(long customerAccountId)
    {
        // Lock what is billed, once (IInvariantLocks takes scope locks once a transaction), then read it again: a
        // scope moved away before its lock is not deleted. A scope billed between the read and the lock is not
        // covered by the locks, so the deletion can't be whole: it throws, the account's transaction rolls back, and
        // the next run starts over, locking that scope with the others.
        var locked = await scopeReader.Query()
            .Where(scope => scope.CustomerAccountId == customerAccountId)
            .Select(scope => scope.Id)
            .ToListAsync();

        await locks.LockAsync(locked);

        var billed = await scopeReader.Query()
            .Where(scope => scope.CustomerAccountId == customerAccountId)
            .Select(scope => scope.Id)
            .ToListAsync();

        if (billed.Except(locked).Any())
        {
            throw new InvalidOperationException(
                "A scope was billed to the account while its scopes were being locked for deletion.");
        }

        // The invitations of every scope deleted below, all of them and in id order, before the first write
        // (IScopeCascades): the scopes are purged one after another, and each purge passes over the invitations.
        await scopeCascades.LockInvitationsAsync(billed, [], []);

        int users = 0, googleUsers = 0, applications = 0;
        var scopes = await ScopesAsync(billed);

        foreach (var scope in scopes)
        {
            var purge = await ScopePurge.PurgeAsync(
                scope, scopeWriter, personReader, googleUserReader, applicationReader, erasedSubjects, scopeCascades);

            if (purge.Errors.Count > 0)
            {
                return new ScopePurgeTotals(0, 0, 0, 0, purge.Errors);
            }

            users += purge.UserCount;
            googleUsers += purge.GoogleUserCount;
            applications += purge.ApplicationCount;
        }

        return new ScopePurgeTotals(scopes.Count, users, googleUsers, applications, [])
        {
            ScopeIds = [.. scopes.Select(scope => scope.PublicId)]
        };
    }

    /// <summary>
    ///     Refuses to write a scope the caller didn't lock, or an account the guard
    ///     (<see cref="SubscriptionBlocksUnderLockAsync" />) didn't. One the person came to own after those locks were
    ///     taken — a scope they created or an ownership gained, neither of which waits for the deletion's locks, or
    ///     an account committed for them by a writer that did not wait for them either (the opening of one, UC-80,
    ///     has waited since #411) — would otherwise be written unlocked, or locked now, after other accounts and out
    ///     of their ascending order. Nothing is written, and the caller leaves its transaction uncommitted: a request
    ///     is told to retry (NFR-33), and a pass takes the person again next run.
    /// </summary>
    /// <returns>
    ///     <c>null</c> when every scope and account is held. <see cref="CustomerCascadeResult.Raced" /> when one is
    ///     not and the transaction did take its locks of that kind: the row was not there to be read when they were
    ///     taken, so another transaction committed it since.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     A scope is not held and the transaction took no scope locks, or an account is not held and the guard never
    ///     ran in it: the caller's mistake, which would fail the same way however often it were sent again.
    /// </exception>
    private CustomerCascadeResult? RequireHeld(IReadOnlyCollection<long> scopeIds, IReadOnlyCollection<long> accountIds)
    {
        var scopes = scopeIds.Where(id => !locks.HoldsScopeLock(id)).ToList();
        var accounts = accountIds.Where(id => !locks.HoldsCustomerAccountLock(id)).ToList();

        if (scopes.Count == 0 && accounts.Count == 0)
        {
            return null;
        }

        var unlocked =
            $"scopes [{string.Join(", ", scopes)}] and customer accounts [{string.Join(", ", accounts)}]";

        if ((scopes.Count > 0 && !locks.TookScopeLocks) || (accounts.Count > 0 && !locks.TookCustomerAccountLocks))
        {
            throw new InvalidOperationException(
                $"The deletion would write {unlocked} in a transaction that never took their locks: the caller " +
                "locks the person's scopes and runs the subscription guard first.");
        }

        return CustomerCascadeResult.Raced(
            $"The deletion would write {unlocked} it didn't lock: the person came to own them after the locks were taken.",
            scopes.Count, accounts.Count);
    }

    private Task<long?> AccountIdOfAsync(long personId) => accountReader.Query()
        .Where(x => x.PersonId == personId)
        .Select(x => (long?)x.Id)
        .FirstOrDefaultAsync();

    /// <summary>
    ///     The account <paramref name="accountId" />, read again once its lock is held, past any copy the context
    ///     tracks: the write takes this one's place. <c>null</c> if it is no longer <paramref name="personId" />'s.
    /// </summary>
    private Task<CustomerAccount?> LockedAccountAsync(long accountId, long personId) => accountReader.Query()
        .AsNoTracking()
        .FirstOrDefaultAsync(x => x.Id == accountId && x.PersonId == personId);

    private async Task<List<Scope>> ScopesAsync(IReadOnlyList<long> ids) =>
        ids.Count == 0 ? [] : await scopeReader.Query().Where(scope => ids.Contains(scope.Id)).ToListAsync();

    // No plan and no grant: the scopes billed to it take no new users (FR-BI-05) until someone pays. No lapse either:
    // a NoPlan account has no grace or suspension, so it shows no deletion date (UC-81) and the pass leaves it alone.
    private async Task<CustomerCascadeResult> WithoutPlanAsync(CustomerAccount account, DateTime now, bool holderless)
    {
        account.Status = CustomerAccountStatuses.NoPlan;
        account.PlanId = null;
        account.IsComplimentary = false;
        account.ComplimentaryUntil = null;
        account.ClearLapse();
        account.UpdatedAt = now;

        if (holderless)
        {
            account.PersonId = null;
        }

        var update = await accountWriter.UpdateAsync(account);

        return update.Success ? CustomerCascadeResult.Done : new CustomerCascadeResult([.. update.Errors]);
    }
}
