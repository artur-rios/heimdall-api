namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>Where a checkout stands at the provider (AF-76j).</summary>
public enum CheckoutStates
{
    /// <summary>Not paid yet, and still payable: a newer checkout cancels it.</summary>
    Open,

    /// <summary>Paid, or billed: its subscription is on the way, so a second one is refused.</summary>
    Paid,

    /// <summary>Canceled or otherwise over without payment: a new checkout may start.</summary>
    Closed
}
