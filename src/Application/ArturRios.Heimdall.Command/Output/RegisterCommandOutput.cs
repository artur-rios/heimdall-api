using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     Result of <see cref="Input.RegisterCommand" />. For UC-47 it is deliberately empty, for the reason
///     <see cref="PasswordRecoveryCommandOutput" /> is: any field describing what happened would say whether the
///     address was already taken. For UC-68, whose caller has shown they hold the code mailed to the address, it
///     carries the person created.
/// </summary>
public class RegisterCommandOutput : CommandOutput, IAuditTarget
{
    /// <summary>The public identifier of the <c>User</c> a code created (UC-68); <c>null</c> for UC-47's answer.</summary>
    public Guid? PersonId { get; init; }

    /// <summary>The created <c>User</c>, so the anonymous request's audit entry names it (NFR-09).</summary>
    public Guid? AuditTargetId() => PersonId;
}
