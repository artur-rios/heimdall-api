using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to set Heimdall's own registration mode (UC-63, FR-RI-06): whether System Admins may be
///     registered by invitation. Only a System Admin sends it, which the controller's role requirement holds.
/// </summary>
public class SetHeimdallRegistrationModeCommand : BaseCommand
{
    /// <summary>
    ///     <c>Closed</c> or <c>InviteOnly</c>, by name. Nullable so a body that omits it is a 400 (AF-63a)
    ///     rather than a silent <c>Closed</c>.
    /// </summary>
    public RegistrationModes? Mode { get; init; }
}
