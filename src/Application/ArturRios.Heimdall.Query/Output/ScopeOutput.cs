using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>
///     Scope data returned by the view/list queries (UC-02). Only externally-facing <c>PublicId</c>
///     identifiers are exposed; internal Ids never leave the data layer.
/// </summary>
public class ScopeOutput : QueryOutput
{
    /// <summary>Public identifier of the scope.</summary>
    public Guid Id { get; init; }

    /// <summary>Scope display name.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Scope description, if any.</summary>
    public string? Description { get; set; }

    /// <summary>Whether Google sign-in is enabled for the scope.</summary>
    public bool GoogleSignInEnabled { get; set; }

    /// <summary>
    ///     Whether anonymous self-registration is open for the scope (UC-47): computed, <c>true</c> exactly
    ///     when <see cref="RegistrationMode" /> is <c>OpenWithInvites</c> or <c>OpenWithoutInvites</c>
    ///     (FR-SR-01, FR-RI-02). Kept for clients that predate the mode.
    /// </summary>
    public bool SelfRegistrationEnabled => RegistrationMode.OpensSelfRegistration();

    /// <summary>How the scope admits registrations (FR-RI-01), written as its name.</summary>
    public RegistrationModes RegistrationMode { get; set; }

    /// <summary>
    ///     The lawful basis this tenant processes its users' data on (see <c>LegalBases</c>), or
    ///     <c>null</c> where it takes the deployment default (NFR-23).
    /// </summary>
    public int? DefaultLegalBasis { get; set; }

    /// <summary>Where this tenant publishes its own privacy notice, if it has one.</summary>
    public string? PrivacyNoticeUri { get; set; }

    /// <summary>Base link for this scope's verification emails, or <c>null</c> to use the global one.</summary>
    public string? EmailVerificationUrl { get; init; }

    /// <summary>Base link for this scope's password-reset emails, or <c>null</c> to use the global one.</summary>
    public string? PasswordResetUrl { get; init; }

    /// <summary>Base link for this scope's invitation emails, or <c>null</c> to use the global one (FR-SR-10).</summary>
    public string? RegistrationInvitationUrl { get; init; }

    /// <summary>The address the scope's users' emails go out from, or <c>null</c> for Heimdall's own (FR-SR-16).</summary>
    public string? SenderAddress { get; init; }

    /// <summary>The display name of the scope's users' emails, or <c>null</c> for the configured one (FR-SR-16).</summary>
    public string? SenderName { get; init; }

    /// <summary>Whether the scope is logically deleted.</summary>
    public bool IsDeleted { get; init; }

    /// <summary>Public identifiers of the scope's owners.</summary>
    public IEnumerable<Guid> OwnerIds { get; init; } = [];

    /// <summary>
    ///     Public identifier of the customer account that pays for the scope (FR-BI-04), or <c>null</c> for an
    ///     unbilled scope.
    /// </summary>
    public Guid? CustomerAccountId { get; init; }

    /// <summary>
    ///     Whether the paying account is frozen — its holder gone, logically deleted or suspended for erasure — which
    ///     leaves the scope taking no new users until a System Admin moves it to an owner's account (UC-82);
    ///     <c>false</c> for an unbilled scope.
    /// </summary>
    public bool CustomerAccountFrozen { get; init; }

    /// <summary>
    ///     Whether the paying account is suspended for a lapse, which leaves the scope readable only by the account's
    ///     holder and refuses its changes, sign-ins and applications; <c>false</c> for an unbilled scope.
    /// </summary>
    public bool CustomerAccountSuspended { get; init; }

    /// <summary>Creation timestamp.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Last update timestamp.</summary>
    public DateTime UpdatedAt { get; set; }
}
