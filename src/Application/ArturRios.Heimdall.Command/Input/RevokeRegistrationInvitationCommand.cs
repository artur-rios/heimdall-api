using System.Text.Json.Serialization;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to revoke an open registration invitation of a target (UC-66, FR-RI-17). The target and the
///     invitation come from the route, the actor from the token; the request has no body.
/// </summary>
public class RevokeRegistrationInvitationCommand : BaseCommand, IActorScoped
{
    /// <summary>The target scope's public id, from the route; <c>null</c> for Heimdall.</summary>
    [JsonIgnore]
    public Guid? ScopeId { get; set; }

    /// <summary>The invitation's public id, from the route.</summary>
    [JsonIgnore]
    public Guid InvitationId { get; set; }

    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    [JsonIgnore]
    public int ActingRole { get; set; }

    /// <summary>
    ///     The application acting with its own token (FR-AP-18), set by the controller's application action and
    ///     cleared by its person action, so it never comes from the request; <c>null</c> when a person acts.
    /// </summary>
    [JsonIgnore]
    public ApplicationTokenPrincipal? ActingApplication { get; set; }
}
