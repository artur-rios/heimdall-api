using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     The checkout the payment provider opened for <see cref="Input.StartCheckoutCommand" /> (UC-76). Its
///     <see cref="Id" /> is the customer account, the audit target.
/// </summary>
public class CheckoutCommandOutput : CommandOutput
{
    /// <summary>Public identifier of the customer account the checkout is for.</summary>
    public Guid Id { get; init; }

    /// <summary>Where the customer pays: the provider's checkout, hosted by heimdall-ui.</summary>
    public string CheckoutUrl { get; init; } = string.Empty;
}
