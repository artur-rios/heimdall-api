using System.Linq.Expressions;
using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Billing;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Shared.Services;

/// <summary>One scope a person's deletion acts on, as the preview shows it.</summary>
public sealed record ScopeImpact(Guid Id, string Name, int Users, int Applications, IReadOnlyList<string> OtherOwners);

/// <summary>
///     What deleting or erasing a person takes with them. <see cref="Deleted" />: the live billed scopes nobody
///     else owns, deleted with them — and, for a permanent deletion, the logically deleted ones too, each counting
///     every member the purge removes. <see cref="Frozen" />: the live scopes their own account pays for that
///     somebody else owns, kept, without a paying account until someone pays. <see cref="Blocking" />: the unbilled
///     scopes nobody else actively owns, which refuse the deletion (NFR-12). A billed scope another account pays
///     for and somebody else owns is not listed: the deletion leaves it as it is. <see cref="SubscriptionBlocks" />:
///     the person's own account has a subscription, which refuses the deletion until it is canceled (FR-BI-18).
/// </summary>
public sealed record DeletionImpact(
    IReadOnlyList<ScopeImpact> Deleted,
    IReadOnlyList<ScopeImpact> Frozen,
    IReadOnlyList<ScopeImpact> Blocking,
    bool SubscriptionBlocks = false);

/// <summary>
///     The one rule both the preview and the deletions use (Review Focus 6). A billed scope is "solely owned" when
///     no other owner is left — one not deleted, whether restricted or waiting on an erasure, still counts: the
///     cascade destroys data, and a restriction can be lifted, while a pending erasure decides the scope itself
///     when it completes. An unbilled scope blocks unless another owner satisfies <see cref="Person.Active" />, as
///     NFR-12's guard has it. The deletions ask under the scope locks they already take, so a co-owner added after
///     the preview keeps the scope.
/// </summary>
public class DeletionImpactReader(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    BillingOptions billing,
    IBillingProvider provider)
{
    /// <summary>
    ///     Whether the person's customer account has a live subscription (FR-BI-18): one the configured provider holds,
    ///     or with billing off any. One a provider no longer configured gave doesn't block: it can't be canceled through
    ///     Heimdall, and the operator cancels it at that provider.
    /// </summary>
    public Task<bool> SubscriptionBlocksAsync(long personId, CancellationToken cancellationToken = default) =>
        personReader.Query()
            .Where(person => person.Id == personId)
            .AnyAsync(SubscriptionHolders, cancellationToken);

    /// <summary>
    ///     The persons <see cref="SubscriptionBlocksAsync" /> answers <c>true</c> for, as a query predicate: the
    ///     anonymisation pass leaves them out of its selection with the same test it skips them with.
    /// </summary>
    public Expression<Func<Person, bool>> SubscriptionHolders =>
        CustomerAccount.HolderHasSubscriptionAtProvider(billing.ConfiguredProviderName(provider));

    /// <summary>
    ///     The preview of a logical deletion or an erasure request, or with <paramref name="permanent" /> of UC-10's
    ///     hard deletion, whose purge also takes the billed scopes they alone own that are already logically
    ///     deleted, and every member of each, deleted or not.
    /// </summary>
    public async Task<DeletionImpact> ImpactAsync(
        long personId, bool permanent = false, CancellationToken cancellationToken = default)
    {
        var owned = await scopeReader.Query()
            .AsNoTracking()
            .Where(scope => scope.Owners.Any(owner => owner.PersonId == personId))
            .Select(scope => new
            {
                scope.Id,
                scope.PublicId,
                scope.Name,
                scope.IsDeleted,
                Billed = scope.CustomerAccountId != null,
                PaidByThem = scope.CustomerAccount != null && scope.CustomerAccount.PersonId == personId,
                Users = scope.Users.Count(user => permanent || !user.Person.IsDeleted) +
                        scope.GoogleUsers.Count(googleUser => permanent || !googleUser.IsDeleted),
                Applications = scope.Applications.Count(application => permanent || !application.IsDeleted)
            })
            .ToListAsync(cancellationToken);

        var billed = owned.Where(x => x.Billed).Select(x => x.Id).ToList();
        var unbilled = owned.Where(x => !x.Billed).Select(x => x.Id).ToList();
        var billedOthers = await OtherOwnersAsync(personId, billed, RemainingOwner, cancellationToken);
        var unbilledOthers = await OtherOwnersAsync(personId, unbilled, Person.Active, cancellationToken);

        ScopeImpact Impact(long id, Guid publicId, string name, int users, int applications) =>
            new(publicId, name, users, applications, billedOthers.TryGetValue(id, out var names) ? names : []);

        return new DeletionImpact(
            [.. owned.Where(x => x.Billed && (permanent || !x.IsDeleted) && !billedOthers.ContainsKey(x.Id))
                .OrderBy(x => x.Name, StringComparer.InvariantCulture).Select(x => Impact(x.Id, x.PublicId, x.Name, x.Users, x.Applications))],
            [.. owned.Where(x => x.Billed && x.PaidByThem && !x.IsDeleted && billedOthers.ContainsKey(x.Id))
                .OrderBy(x => x.Name, StringComparer.InvariantCulture).Select(x => Impact(x.Id, x.PublicId, x.Name, x.Users, x.Applications))],
            [.. owned.Where(x => !x.Billed && !unbilledOthers.ContainsKey(x.Id))
                .OrderBy(x => x.Name, StringComparer.InvariantCulture).Select(x => Impact(x.Id, x.PublicId, x.Name, x.Users, x.Applications))],
            await SubscriptionBlocksAsync(personId, cancellationToken));
    }

    /// <summary>
    ///     The billed scopes the person owns that nobody else actively owns: live ones only when
    ///     <paramref name="includeDeleted" /> is false (the suspension), soft-deleted ones too otherwise (the end).
    /// </summary>
    public async Task<IReadOnlyList<long>> SoleBilledScopeIdsAsync(
        long personId, bool includeDeleted, CancellationToken cancellationToken = default)
    {
        var billed = await scopeReader.Query()
            .Where(scope => scope.CustomerAccountId != null && (includeDeleted || !scope.IsDeleted) &&
                            scope.Owners.Any(owner => owner.PersonId == personId))
            .Select(scope => scope.Id)
            .ToListAsync(cancellationToken);

        var others = await OtherOwnersAsync(personId, billed, RemainingOwner, cancellationToken);

        return [.. billed.Where(id => !others.ContainsKey(id))];
    }

    /// <summary>An owner who keeps a billed scope from the cascade: anyone not deleted.</summary>
    private static Expression<Func<Person, bool>> RemainingOwner { get; } = person => !person.IsDeleted;

    private async Task<Dictionary<long, IReadOnlyList<string>>> OtherOwnersAsync(
        long personId, IReadOnlyCollection<long> scopeIds, Expression<Func<Person, bool>> counts,
        CancellationToken cancellationToken)
    {
        if (scopeIds.Count == 0)
        {
            return [];
        }

        var rows = await personReader.Query()
            .Where(counts)
            .Where(other => other.Id != personId)
            .SelectMany(other => other.ScopeOwnerships
                .Where(ownership => scopeIds.Contains(ownership.ScopeId))
                .Select(ownership => new { ownership.ScopeId, other.Name }))
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(row => row.ScopeId)
            .ToDictionary(group => group.Key,
                group => (IReadOnlyList<string>)[.. group.Select(row => row.Name).Order()]);
    }
}
