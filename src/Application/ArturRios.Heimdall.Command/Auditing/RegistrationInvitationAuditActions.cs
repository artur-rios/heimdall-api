namespace ArturRios.Heimdall.Command.Auditing;

/// <summary>
///     The registration invitation events no command of their own names (NFR-09, FR-RI-15): each invitation a
///     send stored, recorded as its own entry with the invitation's public id as target. Never the address or the
///     code (NFR-22, FR-RI-09).
/// </summary>
public static class RegistrationInvitationAuditActions
{
    /// <summary>An invitation whose code Heimdall emailed.</summary>
    public const string Sent = "RegistrationInvitationSent";

    /// <summary>An invitation whose code went to the calling application instead (<c>caller</c> delivery, FR-RI-28).</summary>
    public const string SentToCaller = "RegistrationInvitationSentToCaller";
}
