using System.Text.Json.Serialization;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to allow or stop an application sending, listing and revoking its scope's registration invitations
///     with its own token (UC-83, FR-AP-17). The scope and the application come from the route, the actor from the
///     token; the body says only <see cref="Enabled" />.
/// </summary>
public class SetApplicationInvitationPermissionCommand : BaseCommand, IActorScoped
{
    /// <summary>Public id of the application's scope, from the route.</summary>
    [JsonIgnore]
    public Guid ScopeId { get; set; }

    /// <summary>Public id of the application, from the route.</summary>
    [JsonIgnore]
    public Guid Id { get; set; }

    /// <summary>
    ///     Whether the application may manage its scope's registration invitations. Required: nullable so that a body
    ///     omitting it is refused rather than read as <c>false</c>.
    /// </summary>
    public bool? Enabled { get; init; }

    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    [JsonIgnore]
    public int ActingRole { get; set; }
}
