using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Shared.Services;

/// <summary>One scope a person's deletion acts on, as the preview shows it.</summary>
public sealed record ScopeImpact(Guid Id, string Name, int Users, int Applications, IReadOnlyList<string> OtherOwners);

/// <summary>
///     What deleting or erasing a person takes with them. <see cref="Deleted" />: the live billed scopes nobody
///     else actively owns, deleted with them. <see cref="Frozen" />: the live billed scopes somebody else actively
///     owns, kept, their account without a plan until someone pays. <see cref="Blocking" />: the unbilled scopes
///     nobody else actively owns, which refuse the deletion (NFR-12).
/// </summary>
public sealed record DeletionImpact(
    IReadOnlyList<ScopeImpact> Deleted,
    IReadOnlyList<ScopeImpact> Frozen,
    IReadOnlyList<ScopeImpact> Blocking);

/// <summary>
///     The one rule both the preview and the deletions use (Review Focus 6): a scope is "solely owned" when no
///     other owner satisfies <see cref="Person.Active" />. The deletions ask under the scope locks they already
///     take, so a co-owner added after the preview keeps the scope.
/// </summary>
public class DeletionImpactReader(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader)
{
    public async Task<DeletionImpact> ImpactAsync(long personId, CancellationToken cancellationToken = default)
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
                Users = scope.Users.Count(user => !user.Person.IsDeleted) +
                        scope.GoogleUsers.Count(googleUser => !googleUser.IsDeleted),
                Applications = scope.Applications.Count(application => !application.IsDeleted)
            })
            .ToListAsync(cancellationToken);

        var others = await OtherActiveOwnersAsync(personId, [.. owned.Select(scope => scope.Id)], cancellationToken);

        ScopeImpact Impact(long id, Guid publicId, string name, int users, int applications) =>
            new(publicId, name, users, applications, others.TryGetValue(id, out var names) ? names : []);

        return new DeletionImpact(
            [.. owned.Where(x => x.Billed && !x.IsDeleted && !others.ContainsKey(x.Id))
                .OrderBy(x => x.Name).Select(x => Impact(x.Id, x.PublicId, x.Name, x.Users, x.Applications))],
            [.. owned.Where(x => x.Billed && !x.IsDeleted && others.ContainsKey(x.Id))
                .OrderBy(x => x.Name).Select(x => Impact(x.Id, x.PublicId, x.Name, x.Users, x.Applications))],
            [.. owned.Where(x => !x.Billed && !others.ContainsKey(x.Id))
                .OrderBy(x => x.Name).Select(x => Impact(x.Id, x.PublicId, x.Name, x.Users, x.Applications))]);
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

        var others = await OtherActiveOwnersAsync(personId, billed, cancellationToken);

        return [.. billed.Where(id => !others.ContainsKey(id))];
    }

    private async Task<Dictionary<long, IReadOnlyList<string>>> OtherActiveOwnersAsync(
        long personId, IReadOnlyCollection<long> scopeIds, CancellationToken cancellationToken)
    {
        if (scopeIds.Count == 0)
        {
            return [];
        }

        var rows = await personReader.Query()
            .Where(Person.Active)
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
