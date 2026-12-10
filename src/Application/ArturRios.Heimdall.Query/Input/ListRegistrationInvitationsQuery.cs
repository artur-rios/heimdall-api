using System.Text.Json.Serialization;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>
///     Request to list a target's registration invitations (UC-65, FR-RI-16), newest first, optionally of one
///     status. <see cref="ScopeId" /> comes from the route, <c>null</c> on Heimdall's, and the actor from the
///     bearer token; neither is bound from the query string.
/// </summary>
public class ListRegistrationInvitationsQuery : BaseQuery, IActorScoped
{
    /// <summary>Public id of the scope whose invitations are listed (from the route); <c>null</c> for Heimdall's.</summary>
    [JsonIgnore]
    public Guid? ScopeId { get; set; }

    /// <summary>Lists only the invitations with this status; every status when omitted.</summary>
    public RegistrationInvitationStatuses? Status { get; set; }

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
