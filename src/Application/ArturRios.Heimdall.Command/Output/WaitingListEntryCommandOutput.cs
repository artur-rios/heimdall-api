using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>The entry a waiting-list write touched (UC-71, UC-73), and its audit target.</summary>
public class WaitingListEntryCommandOutput : CommandOutput, IAuditTarget
{
    public Guid Id { get; init; }

    public Guid? AuditTargetId() => Id;
}
