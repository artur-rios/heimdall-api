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
///     Handles <see cref="ListScopeGoogleUsersQuery" /> (UC-27, FR-GO-14): lists the Google Users of a
///     scope with pagination and optional name/email filters, excluding logically deleted records
///     unless explicitly requested (FR-GO-17). A missing or logically deleted scope is AF-27a
///     (<c>ScopeNotFound</c>); an actor who does not own the scope is AF-27b (<c>NotScopeOwner</c>).
///     A System Admin bypasses the ownership check.
/// </summary>
/// <remarks>
///     The counterpart of <see cref="GetGoogleUserByIdQueryHandler" />, and deliberately stricter: the
///     authorization matrix grants a Google User a read of *themselves*, never a listing, so there is
///     no self-read branch here. The <c>RoleRequirement</c> on the endpoint keeps every <c>User</c>
///     out before this runs, and this check answers for the Scope Admin the attribute cannot judge.
/// </remarks>
public class ListScopeGoogleUsersQueryHandler(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
    IScopeOwnershipChecker scopeOwnership,
    IValidator<ListScopeGoogleUsersQuery> validator)
    : IPaginatedQueryHandlerAsync<ListScopeGoogleUsersQuery, GoogleUserOutput>
{
    public async Task<PaginatedOutput<GoogleUserOutput>> HandleAsync(ListScopeGoogleUsersQuery query, CancellationToken cancellationToken = default)
    {
        var output = PaginatedOutput<GoogleUserOutput>.New;

        // NFR-10: page number/size bounds and filter length, validated before any query runs.
        var validation = await validator.ValidateAsync(query, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-27a: the target scope must exist and not be logically deleted.
        var scope = await scopeReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == query.ScopeId && !x.IsDeleted, cancellationToken);

        if (scope is null)
        {
            return output.WithError(GoogleUserMessages.ScopeNotFound);
        }

        // AF-27b: a Scope Admin may only read a scope they own; a System Admin bypasses.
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
                : GoogleUserMessages.NotScopeOwner);
        }

        var googleUsers = googleUserReader.Query().Where(x => x.ScopeId == scope.Id);

        // UC-27 step 3 (FR-GO-17).
        // NFR-24: a restricted identity is withheld from tenant-facing listings, whatever
        // IncludeDeleted says — the two states are independent. Not hidden from everyone: the
        // subject's own export still returns it, and a System Admin resolving the dispute can still
        // reach it by id. But a scope's administrator working through their user list has no
        // business acting on a record whose processing is suspended.
        googleUsers = googleUsers.Where(x => x.ProcessingRestrictedAt == null);

        if (!query.IncludeDeleted)
        {
            googleUsers = googleUsers.Where(x => !x.IsDeleted);
        }

        // FR-GO-14's filtering, in the vocabulary ListScopePersonsQueryHandler already uses:
        // case-insensitive substring matches, which translate to LOWER() … LIKE in SQL.
        if (!string.IsNullOrWhiteSpace(query.Name))
        {
            var name = query.Name.ToLowerInvariant();
            googleUsers = googleUsers.Where(x => x.Name.ToLower().Contains(name));
        }

        if (!string.IsNullOrWhiteSpace(query.Email))
        {
            var email = query.Email.ToLowerInvariant();
            googleUsers = googleUsers.Where(x => x.Email.ToLower().Contains(email));
        }

        var projected = googleUsers.Select(x => new GoogleUserOutput
        {
            Id = x.PublicId,
            GoogleId = x.GoogleId,
            Name = x.Name,
            Email = x.Email,
            EmailVerified = x.EmailVerified,
            ProfilePictureUrl = x.ProfilePictureUrl,
            IsDeleted = x.IsDeleted,
            ScopeId = x.Scope.PublicId,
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

        // UC-27 step 4.
        return page.WithMessage(GoogleUserMessages.GoogleUsersRetrievedSuccessfully);
    }
}
