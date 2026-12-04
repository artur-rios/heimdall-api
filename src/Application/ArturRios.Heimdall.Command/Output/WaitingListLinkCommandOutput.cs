using System.Text.Json.Serialization;
using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     The answer to following a waiting-list link (UC-71): no data. The caller is anonymous and holds only the token,
///     so the entry's identifier — the System Admins' handle on it (UC-73) — is kept for the audit trail and never
///     put on the wire.
/// </summary>
public class WaitingListLinkCommandOutput : CommandOutput, IAuditTarget
{
    [JsonIgnore]
    public Guid Id { get; init; }

    public Guid? AuditTargetId() => Id;
}
