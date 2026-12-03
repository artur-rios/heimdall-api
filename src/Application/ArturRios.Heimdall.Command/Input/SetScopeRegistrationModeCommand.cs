using System.Text.Json.Serialization;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to set how anonymous callers may register in a scope (UC-62, FR-RI-04). Shaped like
///     <see cref="SetSelfRegistrationCommand" />: the scope comes from the route and the actor from the token.
/// </summary>
public class SetScopeRegistrationModeCommand : BaseCommand, IActorScoped
{
    [JsonIgnore]
    public Guid Id { get; set; }

    /// <summary>
    ///     The mode to set, by name (FR-RI-01). Nullable so a body that omits it is a 400 (AF-62a) rather than
    ///     a silent <c>Closed</c>, the enum's default.
    /// </summary>
    public RegistrationModes? Mode { get; init; }

    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    [JsonIgnore]
    public int ActingRole { get; set; }
}
