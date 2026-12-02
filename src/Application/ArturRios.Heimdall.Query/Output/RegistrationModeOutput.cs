using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>The answer to the anonymous registration mode lookup (FR-RI-19). Reveals nothing about any person.</summary>
public class RegistrationModeOutput : QueryOutput
{
    public RegistrationModes Mode { get; init; }
}
