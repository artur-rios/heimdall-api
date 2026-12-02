using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>Heimdall's registration mode and when it was set (UC-63, FR-RI-06).</summary>
public class HeimdallRegistrationModeOutput : QueryOutput
{
    /// <summary>Heimdall's registration mode, <c>Closed</c> or <c>InviteOnly</c>, written as its name.</summary>
    public RegistrationModes Mode { get; init; }

    /// <summary>When the mode was last set.</summary>
    public DateTime UpdatedAt { get; init; }
}
