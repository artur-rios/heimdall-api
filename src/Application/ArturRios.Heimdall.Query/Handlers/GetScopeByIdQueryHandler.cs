using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="GetScopeByIdQuery" /> (UC-02, FR-SC-02): retrieves a scope by its
///     <c>PublicId</c>, excluding logically deleted scopes unless explicitly requested (FR-SC-07),
///     then applies the use case's per-actor visibility rule. A missing scope is AF-02a
///     (<c>ScopeNotFound</c>); a scope the caller may not see is AF-02b
///     (<c>NotAuthorizedToViewScope</c>). Both are returned as errors rather than thrown.
/// </summary>
public class GetScopeByIdQueryHandler(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IScopeOwnershipChecker scopeOwnership)
    : IQueryHandlerAsync<GetScopeByIdQuery, ScopeOutput>
{
    /// <summary>
    ///     The scope plus the one membership fact the visibility rule needs and
    ///     <see cref="ScopeOutput" /> does not carry. Ownership needs no extra field: the output
    ///     already lists the owners' <c>PublicId</c>s.
    /// </summary>
    private sealed class ScopeProjection
    {
        public long ScopeId { get; init; }

        public bool ActorBelongsToScope { get; init; }

        public ScopeOutput Output { get; init; } = null!;
    }

    public async Task<DataOutput<ScopeOutput?>> HandleAsync(GetScopeByIdQuery query, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<ScopeOutput?>.New;

        var scope = await scopeReader.Query()
            .Where(x => x.PublicId == query.Id && (query.IncludeDeleted || !x.IsDeleted))
            .Select(x => new ScopeProjection
            {
                ScopeId = x.Id,
                ActorBelongsToScope = x.Users.Any(user => user.Person.PublicId == query.ActingPersonId),
                Output = new ScopeOutput
                {
                    Id = x.PublicId,
                    Name = x.Name,
                    Description = x.Description,
                    GoogleSignInEnabled = x.GoogleSignInEnabled,
                    // Scope.OpenToSelfRegistration, spelt out: a projection cannot invoke an expression.
                    RegistrationMode = x.RegistrationMode,
                    DefaultLegalBasis = x.DefaultLegalBasis,
                    PrivacyNoticeUri = x.PrivacyNoticeUri,
                    EmailVerificationUrl = x.EmailVerificationUrl,
                    PasswordResetUrl = x.PasswordResetUrl,
                    RegistrationInvitationUrl = x.RegistrationInvitationUrl,
                    SenderAddress = x.EmailSenderAddress,
                    SenderName = x.EmailSenderName,
                    IsDeleted = x.IsDeleted,
                    OwnerIds = x.Owners.Select(owner => owner.Person.PublicId).ToList(),
                    CustomerAccountId = x.CustomerAccount == null ? null : x.CustomerAccount.PublicId,
                    // CustomerAccount.Frozen, inline: the projection cannot call an expression.
                    CustomerAccountFrozen = x.CustomerAccount != null &&
                                            (x.CustomerAccount.PersonId == null || x.CustomerAccount.Person!.IsDeleted ||
                                             (x.CustomerAccount.Person.ErasureRequestedAt != null &&
                                              x.CustomerAccount.Person.ErasureBlockedReason == null)),
                    CustomerAccountSuspended = x.CustomerAccount != null &&
                                                  x.CustomerAccount.Status == CustomerAccountStatuses.Suspended,
                    CreatedAt = x.CreatedAt,
                    UpdatedAt = x.UpdatedAt
                }
            })
            .FirstOrDefaultAsync(cancellationToken);

        // AF-02a: no such scope (or it is logically deleted and was not explicitly requested).
        if (scope is null)
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        // AF-02b: the caller is not allowed to see this scope.
        if (!MayView(query, scope))
        {
            return output.WithError(ScopeMessages.NotAuthorizedToViewScope);
        }

        // Ruling 11: an owner of a scope billed to a suspended account reads it only when they hold the account.
        if (query.ActingRole == (int)Roles.ScopeAdmin &&
            await scopeOwnership.CheckAsync(query.ActingRole, query.ActingPersonId, scope.ScopeId, ScopeIntents.Read,
                cancellationToken) == ScopeAccess.Suspended)
        {
            return output.WithError(CustomerAccountMessages.AccountSuspended);
        }

        return output
            .WithData(scope.Output)
            .WithMessage(ScopeMessages.ScopeRetrievedSuccessfully);
    }

    /// <summary>
    ///     UC-02 step 2: a System Admin sees every scope, a Scope Admin only the scopes they own, and
    ///     a User only the scope they belong to. Any other role is denied, so a role added later
    ///     cannot inherit read access to every scope by default.
    /// </summary>
    private static bool MayView(GetScopeByIdQuery query, ScopeProjection scope) => query.ActingRole switch
    {
        (int)Roles.SystemAdmin => true,
        (int)Roles.ScopeAdmin => scope.Output.OwnerIds.Contains(query.ActingPersonId),
        (int)Roles.User => scope.ActorBelongsToScope,
        _ => false
    };
}
