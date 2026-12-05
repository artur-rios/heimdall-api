using System.Text.Json.Serialization;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     UC-78: a customer opens the payment provider's portal for their own account. The request has no body: the
///     acting fields are set from the token, never bound from the request.
/// </summary>
public class OpenBillingPortalCommand : BaseCommand, IActorScoped
{
    /// <summary>The caller, from their token; never bound from the request.</summary>
    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    /// <summary>The caller's role, from their token; never bound from the request.</summary>
    [JsonIgnore]
    public int ActingRole { get; set; }
}
