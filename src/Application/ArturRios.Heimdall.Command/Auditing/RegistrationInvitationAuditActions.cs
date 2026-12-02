namespace ArturRios.Heimdall.Command.Auditing;

/// <summary>
///     The registration invitation events no command of their own names (NFR-09, FR-RI-15): each invitation a
///     send stored, recorded as its own entry with the invitation's public id as target. Never the address or the
///     code (NFR-22, FR-RI-09).
/// </summary>
public static class RegistrationInvitationAuditActions
{
    public const string Sent = "RegistrationInvitationSent";
}
