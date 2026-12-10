using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Shared.Services;

/// <summary>
///     Default <see cref="IApplicationActorChecker" />: one indexed read of the credential with its application and
///     scope, so revoking a credential (UC-55), letting it expire, deleting the application or its scope, suspending
///     the scope's account, or turning the permission off (UC-83) takes effect at the next request, for tokens
///     already issued as much as for new ones.
/// </summary>
public class ApplicationActorChecker(IAsyncReadOnlyRepository<ApplicationCredential, long> credentialReader)
    : IApplicationActorChecker
{
    public Task<LiveApplication?> FindLiveAsync(
        ApplicationTokenPrincipal principal, CancellationToken cancellationToken = default) =>
        credentialReader.Query()
            .Where(ApplicationCredential.LiveAt(DateTime.UtcNow))
            .Where(x => x.PublicId == principal.CredentialId &&
                        x.Application.PublicId == principal.ApplicationId &&
                        !x.Application.IsDeleted &&
                        x.Application.Scope.PublicId == principal.ScopeId &&
                        !x.Application.Scope.IsDeleted &&
                        // AF-57b (FR-BI-22): an application in a scope billed to a Suspended account is
                        // inactive. Its tokens are not revoked (ruling 13): this check refuses them until
                        // the account is restored, and answers as for any other inactive token.
                        (x.Application.Scope.CustomerAccount == null ||
                         x.Application.Scope.CustomerAccount.Status != CustomerAccountStatuses.Suspended))
            .Select(x => new LiveApplication(
                x.Application.Id,
                x.Application.PublicId,
                x.Application.Name,
                x.Application.ScopeId,
                x.Application.Scope.PublicId,
                x.PublicId,
                x.Application.CanSendRegistrationInvitations))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<ApplicationActorCheck> CheckInvitationsAsync(
        ApplicationTokenPrincipal principal, Guid scopePublicId, CancellationToken cancellationToken = default)
    {
        var application = await FindLiveAsync(principal, cancellationToken);

        if (application is null)
        {
            return new ApplicationActorCheck(ApplicationActorAccess.NotAccepted, null);
        }

        return application.ScopePublicId == scopePublicId && application.CanSendRegistrationInvitations
            ? new ApplicationActorCheck(ApplicationActorAccess.Allowed, application)
            : new ApplicationActorCheck(ApplicationActorAccess.Forbidden, null);
    }
}
