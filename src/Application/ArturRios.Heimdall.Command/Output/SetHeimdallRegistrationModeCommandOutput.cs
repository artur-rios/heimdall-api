using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>Heimdall's registration mode as set by <see cref="Input.SetHeimdallRegistrationModeCommand" /> (UC-63).</summary>
public class SetHeimdallRegistrationModeCommandOutput : CommandOutput
{
    /// <summary>Heimdall's registration mode, <c>Closed</c> or <c>InviteOnly</c>, written as its name (FR-RI-06).</summary>
    public RegistrationModes Mode { get; init; }

    /// <summary>When the mode was set.</summary>
    public DateTime UpdatedAt { get; init; }
}
