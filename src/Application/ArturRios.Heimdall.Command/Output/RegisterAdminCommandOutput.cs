using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>Result of <see cref="Input.RegisterAdminCommand" /> (UC-69): the <c>SystemAdmin</c> it created.</summary>
public class RegisterAdminCommandOutput : CommandOutput, IAuditTarget
{
    /// <summary>The new administrator's public identifier, which the invitation also records (FR-RI-21).</summary>
    public Guid PersonId { get; init; }

    /// <summary>The created <c>SystemAdmin</c>, so the anonymous request's audit entry names it (NFR-09).</summary>
    public Guid? AuditTargetId() => PersonId;
}
