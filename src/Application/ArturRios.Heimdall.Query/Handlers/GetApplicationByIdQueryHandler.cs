using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;
using Application = ArturRios.Heimdall.Domain.Entities.Application;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="GetApplicationByIdQuery" /> (UC-17, FR-AP-04): retrieves an application by
///     its <c>PublicId</c> within the addressed scope, excluding logically deleted applications
///     unless explicitly requested (FR-AP-09), then applies the use case's visibility rule — a System
///     Admin sees any application, a Scope Admin only the ones they own. A miss is AF-17a
///     (<c>ApplicationNotFound</c>); an application the caller may not see is AF-17b
///     (<c>NotAuthorizedToViewApplication</c>). Both are returned as errors rather than thrown.
/// </summary>
public class GetApplicationByIdQueryHandler(
    IAsyncReadOnlyRepository<Application, long> applicationReader,
    IScopeOwnershipChecker scopeOwnership)
    : IQueryHandlerAsync<GetApplicationByIdQuery, ApplicationOutput>
{
    public async Task<DataOutput<ApplicationOutput?>> HandleAsync(GetApplicationByIdQuery query, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<ApplicationOutput?>.New;

        // The route's scopeId qualifies the lookup: an application that exists in another scope is
        // not the resource this path addresses, so it falls out here rather than at the rule below.
        var found = await applicationReader.Query()
            .Where(x => x.PublicId == query.Id && x.Scope.PublicId == query.ScopeId &&
                        (query.IncludeDeleted || !x.IsDeleted))
            .Select(x => new
            {
                Output = new ApplicationOutput
                {
                    Id = x.PublicId,
                    Name = x.Name,
                    ScopeId = x.Scope.PublicId,
                    OwnerId = x.Owner.PublicId,
                    IsDeleted = x.IsDeleted,
                    CanSendRegistrationInvitations = x.CanSendRegistrationInvitations,
                    CreatedAt = x.CreatedAt,
                    UpdatedAt = x.UpdatedAt
                },
                ScopeInternalId = x.ScopeId,
                OwnerOwnsScope = x.Owner.ScopeOwnerships.Any(ownership => ownership.ScopeId == x.ScopeId)
            })
            .FirstOrDefaultAsync(cancellationToken);

        var application = found?.Output;

        // AF-17a: no such application under this scope (or it is logically deleted and was not
        // explicitly requested). Checked before authorization, so both alternative flows stay
        // observable — a GUID nobody holds cannot be told apart from one the caller may not see.
        if (application is null)
        {
            return output.WithError(ApplicationMessages.ApplicationNotFound);
        }

        // AF-17b (UC-17 step 2): a System Admin sees every application; anyone else must own it.
        // Owning the *scope* is not by itself grounds to read another owner's application, so the
        // rule compares the owner rather than consulting IScopeOwnershipChecker.
        //
        // Owning the application is not enough by itself either: FR-AP-03 makes an owner someone who
        // owns the application's scope, and UC-22 can take that away while leaving them named as the
        // owner. Without this a Scope Admin removed from a scope kept reading, renaming and deleting
        // its applications — everything but listing them, which does check the scope.
        if (query.ActingRole != (int)Roles.SystemAdmin &&
            (application.OwnerId != query.ActingPersonId || !found!.OwnerOwnsScope))
        {
            return output.WithError(ApplicationMessages.NotAuthorizedToViewApplication);
        }

        // Ruling 11: the owner of an application in a scope billed to a suspended account reads it only when
        // they hold the account. Asked after the owner test above, so a stranger keeps the 403.
        if (query.ActingRole != (int)Roles.SystemAdmin &&
            await scopeOwnership.CheckAsync(query.ActingRole, query.ActingPersonId, found!.ScopeInternalId,
                ScopeIntents.Read, cancellationToken) == ScopeAccess.Suspended)
        {
            return output.WithError(CustomerAccountMessages.AccountSuspended);
        }

        return output
            .WithData(application)
            .WithMessage(ApplicationMessages.ApplicationRetrievedSuccessfully);
    }
}
