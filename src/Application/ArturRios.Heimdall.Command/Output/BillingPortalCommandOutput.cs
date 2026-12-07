using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     The portal session the payment provider opened for <see cref="Input.OpenBillingPortalCommand" /> (UC-78). Its
///     <see cref="Id" /> is the customer account, the audit target; the audit trail records that and nothing else of
///     the output, so <see cref="Url" />, a session credential, is never stored.
/// </summary>
public class BillingPortalCommandOutput : CommandOutput
{
    /// <summary>Public identifier of the customer account the portal is for.</summary>
    public Guid Id { get; init; }

    /// <summary>Where the customer manages their payment: the provider's portal.</summary>
    public string Url { get; init; } = string.Empty;
}
