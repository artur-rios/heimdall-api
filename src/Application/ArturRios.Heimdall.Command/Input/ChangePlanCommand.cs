using System.Text.Json.Serialization;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     UC-77: a customer asks the payment provider to move their subscription to a plan and billing cycle. Nothing
///     else is read from the caller: the price is the provider's configuration, never the request's. The acting
///     fields are set from the token, never bound from the body.
/// </summary>
public class ChangePlanCommand : BaseCommand, IActorScoped
{
    /// <summary>The plan's code: <c>starter</c>, <c>growth</c> or <c>scale</c>.</summary>
    public string? Plan { get; init; }

    /// <summary>The billing cycle: <c>monthly</c> or <c>yearly</c>.</summary>
    public string? Cycle { get; init; }

    /// <summary>The caller, from their token; never bound from the request.</summary>
    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    /// <summary>The caller's role, from their token; never bound from the request.</summary>
    [JsonIgnore]
    public int ActingRole { get; set; }
}
