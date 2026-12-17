using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     The scope as updated by <see cref="Input.SetGoogleSignInCommand" /> (UC-24) — step 5 of the
///     main flow returns the scope, not just the flag. Only externally-facing <c>PublicId</c>
///     identifiers are exposed; internal Ids never leave the data layer. <c>IsDeleted</c> is absent:
///     the handler only ever answers for a non-deleted scope (AF-24a), so it would be <c>false</c> on
///     every response by construction.
/// </summary>
public class SetGoogleSignInCommandOutput : CommandOutput
{
    /// <summary>Public identifier of the scope.</summary>
    public Guid Id { get; init; }

    /// <summary>Scope display name.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Scope description, if any.</summary>
    public string? Description { get; init; }

    /// <summary>Whether Google sign-in is enabled for the scope, as just set.</summary>
    public bool GoogleSignInEnabled { get; init; }

    /// <summary>
    ///     Whether anonymous self-registration is open for the scope (UC-47): computed, <c>true</c> exactly
    ///     when <see cref="RegistrationMode" /> is <c>OpenWithInvites</c> or <c>OpenWithoutInvites</c>
    ///     (FR-SR-01, FR-RI-02). Kept for clients that predate the mode.
    /// </summary>
    public bool SelfRegistrationEnabled => RegistrationMode.OpensSelfRegistration();

    /// <summary>How the scope admits registrations (FR-RI-01), written as its name.</summary>
    public RegistrationModes RegistrationMode { get; init; }

    /// <summary>Base link for this scope's verification emails, or <c>null</c> to use the global one.</summary>
    public string? EmailVerificationUrl { get; set; }

    /// <summary>Base link for this scope's password-reset emails, or <c>null</c> to use the global one.</summary>
    public string? PasswordResetUrl { get; set; }

    /// <summary>Base link for this scope's invitation emails, or <c>null</c> to use the global one (FR-SR-10).</summary>
    public string? RegistrationInvitationUrl { get; set; }

    /// <summary>The address the scope's users' emails go out from, or <c>null</c> for Heimdall's own (FR-SR-16).</summary>
    public string? SenderAddress { get; set; }

    /// <summary>The display name of the scope's users' emails, or <c>null</c> for the configured one (FR-SR-16).</summary>
    public string? SenderName { get; set; }

    /// <summary>Public identifiers of the scope's owners.</summary>
    public IEnumerable<Guid> OwnerIds { get; init; } = [];

    /// <summary>Creation timestamp.</summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>Last update timestamp.</summary>
    public DateTime UpdatedAt { get; init; }
}
