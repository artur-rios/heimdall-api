using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>What one registration invitation email says, and where its link points (FR-RI-14).</summary>
/// <param name="To">The invited address.</param>
/// <param name="Code">The code as displayed, <c>XXXX-XXXX-XXXX-XXXX</c>; only its digest is stored.</param>
/// <param name="TargetName">The scope's name, or <c>Heimdall</c> for an invitation to become a System Admin or a customer.</param>
/// <param name="InviterName">Who sent it.</param>
/// <param name="ExpiresAt">When the code stops working.</param>
/// <param name="ScopeId">The scope's public id, or <c>null</c> for a Heimdall invitation.</param>
/// <param name="ScopeLinkBase">
///     The scope's own invitation link base (FR-SR-10), or <c>null</c> to use the deployment's setting.
/// </param>
/// <param name="Kind">What the code registers (FR-RI-25), which decides the wording and, for Heimdall, the link.</param>
/// <param name="Sender">The scope's sender (FR-SR-17), or <c>null</c> for Heimdall's own.</param>
public sealed record RegistrationInvitationEmail(
    string To,
    string Code,
    string TargetName,
    string InviterName,
    DateTime ExpiresAt,
    Guid? ScopeId,
    string? ScopeLinkBase,
    RegistrationInvitationKinds Kind,
    EmailSender? Sender = null);
