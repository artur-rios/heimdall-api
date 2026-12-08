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
///     Handles <see cref="ListScopePersonsQuery" /> (UC-07, FR-PE-04): lists the <c>User</c> persons
///     of a scope with pagination and optional name/email filters, excluding logically deleted
///     persons unless explicitly requested (FR-PE-08). A missing or logically deleted scope is AF-07a
///     (<c>ScopeNotFound</c>); an actor who does not own the scope is AF-07b (<c>NotScopeOwner</c>).
///     A System Admin bypasses the ownership check.
/// </summary>
public class ListScopePersonsQueryHandler(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IScopeOwnershipChecker scopeOwnership,
    IValidator<ListScopePersonsQuery> validator)
    : IPaginatedQueryHandlerAsync<ListScopePersonsQuery, PersonOutput>
{
    public async Task<PaginatedOutput<PersonOutput>> HandleAsync(ListScopePersonsQuery query, CancellationToken cancellationToken = default)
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

        var persons = personReader.Query()
            .Where(x => x.ScopeMembership != null && x.ScopeMembership.ScopeId == scope.Id);

        // NFR-24: a restricted identity is withheld from tenant-facing listings, whatever
        // IncludeDeleted says — the two states are independent. Not hidden from everyone: the
        // subject's own export still returns it, and a System Admin resolving the dispute can still
        // reach it by id. But a scope's administrator working through their user list has no
        // business acting on a record whose processing is suspended.
        persons = persons.Where(x => x.ProcessingRestrictedAt == null);

        if (!query.IncludeDeleted)
        {
            persons = persons.Where(x => !x.IsDeleted);
        }

        if (!string.IsNullOrWhiteSpace(query.Name))
        {
            var name = query.Name.ToLowerInvariant();
            persons = persons.Where(x => x.Name.ToLower().Contains(name));
        }

        if (!string.IsNullOrWhiteSpace(query.Email))
        {
            var email = query.Email.ToLowerInvariant();
            persons = persons.Where(x => x.Email.ToLower().Contains(email));
        }

        // FR-PE-19, as in ListScopeOwners: a Scope Admin sees only the ownerships of scopes they own
        // too, a System Admin all of them. A User owns no scope (FR-SC-08), so this normally trims
        // nothing; it is applied so the projection cannot say more than the rule allows.
        var visibleScopeIds = await OwnedScopeVisibility.ScopesVisibleToAsync(
            personReader, query.ActingRole, query.ActingPersonId, cancellationToken);
        var seesEveryOwnership = visibleScopeIds is null;
        var visible = visibleScopeIds ?? [];

        var projected = persons.Select(x => new PersonOutput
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
