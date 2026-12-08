using ArturRios.Data.Relational.Core.Interfaces;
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
///     (<see cref="LockedPerson.LockAsync" />), so "alone" is still true when it is acted on.
/// </summary>
public interface ICustomerScopeCascade
{
    /// <summary>The preview, by the rule the deletions use.</summary>
    Task<DeletionImpact> ImpactAsync(long personId, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Whether the person's customer account has a subscription, which refuses UC-09, UC-10 and UC-42, and
    ///     which the anonymisation pass skips (FR-BI-18).
    /// </summary>
    Task<bool> SubscriptionBlocksAsync(long personId, CancellationToken cancellationToken = default);

    /// <summary>
    ///     UC-09 and UC-42's suspension: soft-deletes the live billed scopes the person alone owns, through UC-04's
    ///     cascade, then leaves the person's own account without a plan or grant, so the scopes others still own
    ///     take no new users.
    /// </summary>
    Task SuspendAsync(long personId, DateTime now);

    /// <summary>
    ///     UC-10 and the erasure's completion: hard-deletes the billed scopes the person alone owns, live or
    ///     soft-deleted, through UC-05's purge; then the person's own account is deleted if no scope is billed to it,
    ///     or else left holderless, its scopes frozen until a System Admin moves them (UC-82).
    /// </summary>
    Task FinishAsync(long personId, DateTime now);

    /// <summary>Deletes a holderless account no scope is billed to any more.</summary>
    Task DeleteIfOrphanedAsync(long? customerAccountId);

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
    public Task<DeletionImpact> ImpactAsync(long personId, CancellationToken cancellationToken = default) =>
        impacts.ImpactAsync(personId, cancellationToken: cancellationToken);

    public Task<bool> SubscriptionBlocksAsync(long personId, CancellationToken cancellationToken = default) =>
        impacts.SubscriptionBlocksAsync(personId, cancellationToken);

    public async Task SuspendAsync(long personId, DateTime now)
    {
        foreach (var scope in await ScopesAsync(await impacts.SoleBilledScopeIdsAsync(personId, includeDeleted: false)))
        {
            // UC-04 steps 3-4: the scope, then its members, at one time.
            await atomicWrites.TryMarkScopeDeletedAsync(scope, now);
            await scopeCascades.MarkMembersDeletedAsync(scope.Id, now);
        }

        if (await accountReader.Query().FirstOrDefaultAsync(x => x.PersonId == personId) is { } account)
        {
            await WithoutPlanAsync(account, now, holderless: false);
        }
    }

    public async Task FinishAsync(long personId, DateTime now)
    {
        var scopes = await ScopesAsync(await impacts.SoleBilledScopeIdsAsync(personId, includeDeleted: true));

        foreach (var scope in scopes)
        {
            var purge = await ScopePurge.PurgeAsync(
                scope, scopeWriter, personReader, googleUserReader, applicationReader, erasedSubjects, scopeCascades);

            if (purge.Errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(" | ", purge.Errors));
            }
        }

        if (await accountReader.Query().FirstOrDefaultAsync(x => x.PersonId == personId) is { } account)
        {
            await WithoutPlanAsync(account, now, holderless: true);
            await DeleteIfOrphanedAsync(account.Id);
        }

        // An account of somebody else's, already holderless, whose last scope this person kept alive.
        foreach (var accountId in scopes.Select(scope => scope.CustomerAccountId).Distinct())
        {
            await DeleteIfOrphanedAsync(accountId);
        }
    }

    public async Task DeleteIfOrphanedAsync(long? customerAccountId)
    {
        if (customerAccountId is not { } id ||
            await scopeReader.Query().AnyAsync(scope => scope.CustomerAccountId == id))
        {
            return;
        }

        if (await accountReader.Query().FirstOrDefaultAsync(x => x.Id == id && x.PersonId == null) is { } account)
        {
            var deletion = await accountWriter.DeleteAsync(account);

            if (!deletion.Success)
            {
                throw new InvalidOperationException(string.Join(" | ", deletion.Errors));
            }
        }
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

    private async Task<List<Scope>> ScopesAsync(IReadOnlyList<long> ids) =>
        ids.Count == 0 ? [] : await scopeReader.Query().Where(scope => ids.Contains(scope.Id)).ToListAsync();

    // No plan and no grant: the scopes billed to it take no new users (FR-BI-05) until someone pays. No lapse either:
    // a NoPlan account has no grace or suspension, so it shows no deletion date (UC-81) and the pass leaves it alone.
    private async Task WithoutPlanAsync(CustomerAccount account, DateTime now, bool holderless)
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

        if (!update.Success)
        {
            throw new InvalidOperationException(string.Join(" | ", update.Errors));
        }
    }
}
