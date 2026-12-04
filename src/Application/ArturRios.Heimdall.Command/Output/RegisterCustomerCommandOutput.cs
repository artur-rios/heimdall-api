using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>Result of <see cref="Input.RegisterCustomerCommand" /> (UC-74): the customer it created.</summary>
public class RegisterCustomerCommandOutput : CommandOutput, IAuditTarget
{
    /// <summary>The new customer's public identifier, which the invitation also records (FR-RI-21).</summary>
    public Guid PersonId { get; init; }

    /// <summary>The created customer, so the anonymous request's audit entry names it (NFR-09).</summary>
    public Guid? AuditTargetId() => PersonId;
}
