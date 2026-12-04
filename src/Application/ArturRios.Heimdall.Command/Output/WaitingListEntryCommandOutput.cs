using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>The entry a System Admin removed (UC-73), and its audit target.</summary>
public class WaitingListEntryCommandOutput : CommandOutput, IAuditTarget
{
    public Guid Id { get; init; }

    public Guid? AuditTargetId() => Id;
}
