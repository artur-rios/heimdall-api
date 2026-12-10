using ArturRios.Heimdall.Shared.Security;

namespace ArturRios.Heimdall.Shared.Services;

/// <summary>What an application token may do where an application acts on a scope's invitations (FR-AP-18).</summary>
public enum ApplicationActorAccess
{
    /// <summary>The token is not honoured: its credential, application or scope is no longer live (UC-57).</summary>
    NotAccepted,

    /// <summary>The token is honoured, but not for this scope, or the application lacks the permission (UC-83).</summary>
    Forbidden,

    /// <summary>The application may act.</summary>
    Allowed
}

/// <summary>An application whose token is still honoured, as the database has it now.</summary>
/// <param name="Id">The application's internal id.</param>
/// <param name="PublicId">The application's <c>PublicId</c>.</param>
/// <param name="Name">The application's name.</param>
/// <param name="ScopeId">Its scope's internal id.</param>
/// <param name="ScopePublicId">Its scope's <c>PublicId</c>.</param>
/// <param name="CredentialPublicId">The <c>PublicId</c> of the credential the token was issued from.</param>
/// <param name="CanSendRegistrationInvitations">Whether it may manage its scope's registration invitations.</param>
public sealed record LiveApplication(
    long Id, Guid PublicId, string Name, long ScopeId, Guid ScopePublicId, Guid CredentialPublicId,
    bool CanSendRegistrationInvitations);

/// <summary>The answer of <see cref="IApplicationActorChecker.CheckInvitationsAsync" />.</summary>
/// <param name="Access">What the application may do.</param>
/// <param name="Application">The application when <paramref name="Access" /> is <c>Allowed</c>; otherwise <c>null</c>.</param>
public sealed record ApplicationActorCheck(ApplicationActorAccess Access, LiveApplication? Application);

/// <summary>
///     Checks an application token, already validated offline, against the database: once for UC-57, and once for
///     an application acting on its scope's registration invitations (UC-64 to UC-66, FR-AP-18).
/// </summary>
public interface IApplicationActorChecker
{
    /// <summary>
    ///     The application the token stands for, when its credential is live, the application and its scope are not
    ///     deleted and agree with the token, and the scope is not billed to a <c>Suspended</c> account (UC-57,
    ///     FR-BI-22); otherwise <c>null</c>.
    /// </summary>
    Task<LiveApplication?> FindLiveAsync(
        ApplicationTokenPrincipal principal, CancellationToken cancellationToken = default);

    /// <summary>
    ///     <c>NotAccepted</c> when <see cref="FindLiveAsync" /> finds nothing; <c>Forbidden</c> when
    ///     <paramref name="scopePublicId" /> is not the application's scope or the application may not send
    ///     registration invitations; otherwise <c>Allowed</c>, with the application.
    /// </summary>
    Task<ApplicationActorCheck> CheckInvitationsAsync(
        ApplicationTokenPrincipal principal, Guid scopePublicId, CancellationToken cancellationToken = default);
}
