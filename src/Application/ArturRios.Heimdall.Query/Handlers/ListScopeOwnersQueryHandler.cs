using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="ListScopeOwnersQuery" /> (UC-07, FR-PE-04): lists the <c>ScopeAdmin</c>
///     owners of a scope with pagination and optional name/email filters, excluding logically deleted
///     persons unless explicitly requested (FR-PE-08). A missing or logically deleted scope is AF-07a
///     (<c>ScopeNotFound</c>); an actor who does not own the scope is AF-07b (<c>NotScopeOwner</c>).
///     A System Admin bypasses the ownership check.
/// </summary>
public class ListScopeOwnersQueryHandler(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IScopeOwnershipChecker scopeOwnership,
    IValidator<ListScopeOwnersQuery> validator)
    : IPaginatedQueryHandlerAsync<ListScopeOwnersQuery, PersonOutput>
{
    public async Task<PaginatedOutput<PersonOutput>> HandleAsync(ListScopeOwnersQuery query, CancellationToken cancellationToken = default)
    {
        var output = PaginatedOutput<PersonOutput>.New;

        // NFR-10: page number/size bounds and filter length, validated before any query runs.
        var validation = await validator.ValidateAsync(query, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-07a: the target scope must exist and not be logically deleted.
        var scope = await scopeReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == query.ScopeId && !x.IsDeleted, cancellationToken);

        if (scope is null)
        {
            return output.WithError(PersonMessages.ScopeNotFound);
        }

        // AF-07b: a Scope Admin may only read a scope they own; a System Admin bypasses.
        var scopeAccess = await scopeOwnership.CheckAsync(
            query.ActingRole,
            query.ActingPersonId,
            scope.Id,
            ScopeIntents.Read,
            cancellationToken);
        if (scopeAccess != ScopeAccess.Allowed)
        {
            return output.WithError(scopeAccess == ScopeAccess.Suspended
                ? CustomerAccountMessages.AccountSuspended
                : PersonMessages.NotScopeOwner);
        }

        var owners = personReader.Query()
            .Where(x => x.ScopeOwnerships.Any(ownership => ownership.ScopeId == scope.Id));

        // NFR-24: a restricted identity is withheld from tenant-facing listings, whatever
        // IncludeDeleted says — the same rule ListScopePersons and ListScopeGoogleUsers apply. An
        // owner is no less a data subject than a User.
        owners = owners.Where(x => x.ProcessingRestrictedAt == null);

        if (!query.IncludeDeleted)
        {
            owners = owners.Where(x => !x.IsDeleted);
        }

        if (!string.IsNullOrWhiteSpace(query.Name))
        {
            var name = query.Name.ToLowerInvariant();
            owners = owners.Where(x => x.Name.ToLower().Contains(name));
        }

        if (!string.IsNullOrWhiteSpace(query.Email))
        {
            var email = query.Email.ToLowerInvariant();
            owners = owners.Where(x => x.Email.ToLower().Contains(email));
        }

        // FR-PE-19: an owner's other scopes are other tenants'. A Scope Admin sees only the
        // ownerships of scopes they own too — which always includes this one — and a System Admin
        // sees them all.
        var visibleScopeIds = await OwnedScopeVisibility.ScopesVisibleToAsync(
            personReader, query.ActingRole, query.ActingPersonId, cancellationToken);
        var seesEveryOwnership = visibleScopeIds is null;
        var visible = visibleScopeIds ?? [];

        var projected = owners.Select(x => new PersonOutput
        {
            Id = x.PublicId,
            Name = x.Name,
            Email = x.Email,
            Role = (int)x.RoleId,
            EmailVerified = x.EmailVerified,
            TwoFactorEnabled = x.TwoFactorAuth != null && x.TwoFactorAuth.IsActive,
            IsDeleted = x.IsDeleted,
            ScopeId = x.ScopeMembership != null ? x.ScopeMembership.Scope.PublicId : null,
            OwnedScopeIds = x.ScopeOwnerships
                .Where(ownership => seesEveryOwnership || visible.Contains(ownership.ScopeId))
                .Select(ownership => ownership.Scope.PublicId)
                .ToList(),
            CreatedAt = x.CreatedAt,
            UpdatedAt = x.UpdatedAt
        });

        // Ordered by name with the public identifier as a tiebreaker, then paginated over that
        // ordering rather than handing PaginateAsync a sort key of its own.
        //
        // Name is not unique, and PostgreSQL gives no ordering guarantee between rows whose sort key
        // ties — each page is a separate query, free to break the tie differently. Two people called
        // "Ana Silva" straddling a page boundary could therefore appear on both pages while somebody
        // else appeared on neither. The tiebreaker makes the total order deterministic, so paging
        // through a list sees every row exactly once.
        var ordered = projected.OrderBy(x => x.Name).ThenBy(x => x.Id);

        var page = await ordered.PaginateAsync(query.PageNumber, query.PageSize, orderBy: null, cancellationToken: cancellationToken);

        return page.WithMessage(PersonMessages.PersonsRetrievedSuccessfully);
    }
}
