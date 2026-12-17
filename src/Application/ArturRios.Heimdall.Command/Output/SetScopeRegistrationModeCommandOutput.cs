using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>The scope as updated by <see cref="Input.SetScopeRegistrationModeCommand" /> (UC-62).</summary>
public class SetScopeRegistrationModeCommandOutput : CommandOutput
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public bool GoogleSignInEnabled { get; set; }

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

    public IEnumerable<Guid> OwnerIds { get; set; } = [];

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
