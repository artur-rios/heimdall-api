using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     UC-70's answer carries no data: whatever it held could differ between a new and a listed address (FR-WL-02).
///     Audited without a target for the same reason — the entry is written after the response, as UC-47's is.
/// </summary>
public class JoinWaitingListCommandOutput : CommandOutput;
