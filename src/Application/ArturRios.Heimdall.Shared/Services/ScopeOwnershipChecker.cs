using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Shared.Services;

/// <summary>
///     Default <see cref="IScopeOwnershipChecker" />: a System Admin bypasses ownership; any other
///     actor is authorized only when a <c>SCOPE_OWNER</c> row links their person id to the scope, and a
///     suspended account's scope refuses everyone but its holder reading or deleting (ruling 11).
/// </summary>
public class ScopeOwnershipChecker(IAsyncReadOnlyRepository<Person, long> personReader) : IScopeOwnershipChecker
{
    public async Task<ScopeAccess> CheckAsync(int actingRole, Guid actingPersonId, long scopeId,
        ScopeIntents intent, CancellationToken cancellationToken = default)
    {
        // A System Admin bypasses the ownership check entirely (no query needed), suspended or not.
        if (actingRole == (int)Roles.SystemAdmin)
        {
            return ScopeAccess.Allowed;
        }

        // One read for ownership, the scope's account status and its holder. A logically deleted person
        // owns nothing: they can no longer authenticate (UC-11 AF-11c), so a token issued before their
        // deletion must not keep working until it expires.
        var ownership = await personReader.Query()
            .Where(person => person.PublicId == actingPersonId && !person.IsDeleted)
            .SelectMany(person => person.ScopeOwnerships
                .Where(owned => owned.ScopeId == scopeId)
                .Select(owned => new
                {
                    Status = owned.Scope.CustomerAccount == null
                        ? (CustomerAccountStatuses?)null
                        : owned.Scope.CustomerAccount.Status,
                    IsHolder = owned.Scope.CustomerAccount != null &&
                               owned.Scope.CustomerAccount.PersonId == person.Id
                }))
            .FirstOrDefaultAsync(cancellationToken);

        if (ownership is null)
        {
            return ScopeAccess.Denied;
        }

        if (ownership.Status != CustomerAccountStatuses.Suspended)
        {
            return ScopeAccess.Allowed;
        }

        // The holder of a suspended account may still look and delete, never change (ruling 11).
        return ownership.IsHolder && intent is ScopeIntents.Read or ScopeIntents.Delete
            ? ScopeAccess.Allowed
            : ScopeAccess.Suspended;
    }
}
