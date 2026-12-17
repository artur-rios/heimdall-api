using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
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
///     Handles <see cref="ListRegistrationInvitationsQuery" /> (UC-65, FR-RI-16): a target's registration
///     invitations, newest first, optionally of one status. A scope's are listed for a System Admin or an owner of
///     the scope; Heimdall's, for which the controller admits System Admins only, when no scope is named.
/// </summary>
/// <remarks>
///     <para>
///         A missing or logically deleted scope is AF-65a, a caller who may not manage it AF-65b. Whether the
///         target's mode still accepts invitations does not matter: closing it is when its owners most want to
///         see what is outstanding.
///     </para>
///     <para>
///         The status is worked out by the database, as one expression per status that follows
///         <see cref="RegistrationInvitation.StatusAt" />, so a filtered page is cut after the filter and its
///         count and pages are right. The sender is named only while a live, unrestricted person (NFR-24); the
///         address, status and times are the invitation's own. The code and its digest are never selected.
///     </para>
/// </remarks>
public class ListRegistrationInvitationsQueryHandler(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<RegistrationInvitation, long> invitationReader,
    IScopeOwnershipChecker scopeOwnership,
    IApplicationActorChecker applications,
    IValidator<ListRegistrationInvitationsQuery> validator)
    : IPaginatedQueryHandlerAsync<ListRegistrationInvitationsQuery, RegistrationInvitationOutput>
{
    public async Task<PaginatedOutput<RegistrationInvitationOutput>> HandleAsync(
        ListRegistrationInvitationsQuery query, CancellationToken cancellationToken = default)
    {
        var output = PaginatedOutput<RegistrationInvitationOutput>.New;

        // NFR-10, AF-65c: page bounds and the status, before any query runs.
        var validation = await validator.ValidateAsync(query, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        long? targetScopeId = null;
        long? sendingApplicationId = null;

        if (query.ActingApplication is { } principal)
        {
            // FR-AP-18: an application lists its own scope's invitations, and only those it sent.
            if (query.ScopeId is not { } applicationScopeId)
            {
                return output.WithError(ApplicationTokenMessages.TokenNotAccepted);
            }

            var check = await applications.CheckInvitationsAsync(principal, applicationScopeId, cancellationToken);

            if (check.Application is not { } application)
            {
                return output.WithError(check.Access == ApplicationActorAccess.Forbidden
                    ? RegistrationInvitationMessages.ApplicationMayNotInvite
                    : ApplicationTokenMessages.TokenNotAccepted);
            }

            targetScopeId = application.ScopeId;
            sendingApplicationId = application.Id;
        }
        else if (query.ScopeId is { } publicId)
        {
            // AF-65a.
            var scope = await scopeReader.Query()
                .FirstOrDefaultAsync(x => x.PublicId == publicId && !x.IsDeleted, cancellationToken);

            if (scope is null)
            {
                return output.WithError(ScopeMessages.ScopeNotFound);
            }

            // AF-65b: a System Admin bypasses; anyone else must own the scope.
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
                    : ScopeMessages.NotScopeOwner);
            }

            targetScopeId = scope.Id;
        }

        // One reading of the clock for every row, so "expired" means the same thing across a page.
        var now = DateTime.UtcNow;

        var invitations = invitationReader.Query().Where(x => x.ScopeId == targetScopeId);

        if (sendingApplicationId is { } applicationId)
        {
            invitations = invitations.Where(x => x.InvitedByApplicationId == applicationId);
        }

        if (query.Status is { } status)
        {
            invitations = invitations.Where(RegistrationInvitation.WithStatusAt(status, now));
        }

        // Newest first with the internal id as tiebreaker, ordered on the entity because the id never reaches
        // the output, then projected and paginated over that ordering. The status is the same precedence as
        // StatusAt, written as a conditional the provider translates to CASE.
        var projected = invitations
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Select(x => new RegistrationInvitationOutput
            {
                Id = x.PublicId,
                Kind = x.Kind,
                ComplimentaryPlan = x.ComplimentaryPlan != null ? x.ComplimentaryPlan.Code : null,
                ComplimentaryUntil = x.ComplimentaryUntil,
                Email = x.Email,
                Status = x.UsedAt != null
                    ? RegistrationInvitationStatuses.Used
                    : x.FailedAttempts >= RegistrationInvitation.MaxFailedAttempts
                        ? RegistrationInvitationStatuses.Exhausted
                        : x.ExpiresAt <= (x.RevokedAt ?? now)
                            ? RegistrationInvitationStatuses.Expired
                            : x.RevokedAt != null
                                ? RegistrationInvitationStatuses.Revoked
                                : RegistrationInvitationStatuses.Pending,
                CreatedAt = x.CreatedAt,
                ExpiresAt = x.ExpiresAt,
                UsedAt = x.UsedAt,
                RevokedAt = x.RevokedAt,
                InvitedById = x.InvitedBy != null && !x.InvitedBy.IsDeleted && x.InvitedBy.ProcessingRestrictedAt == null
                    ? x.InvitedBy.PublicId
                    : null,
                InvitedByName = x.InvitedBy != null && !x.InvitedBy.IsDeleted && x.InvitedBy.ProcessingRestrictedAt == null
                    ? x.InvitedBy.Name
                    : null,
                // FR-RI-26: an application is not a person, so it is named while it exists, deleted or not.
                InvitedByApplicationId = x.InvitedByApplication != null ? x.InvitedByApplication.PublicId : null,
                InvitedByApplicationName = x.InvitedByApplication != null ? x.InvitedByApplication.Name : null,
                Delivery = x.Delivery
            });

        return await projected.PaginateAsync(
            query.PageNumber, query.PageSize, orderBy: null, cancellationToken: cancellationToken);
    }
}
