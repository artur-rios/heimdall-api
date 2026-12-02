using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>Result of <see cref="Input.RegisterAdminCommand" /> (UC-69): the <c>SystemAdmin</c> it created.</summary>
public class RegisterAdminCommandOutput : CommandOutput
{
    /// <summary>The new administrator's public identifier, which the invitation also records (FR-RI-21).</summary>
    public Guid PersonId { get; init; }
}
