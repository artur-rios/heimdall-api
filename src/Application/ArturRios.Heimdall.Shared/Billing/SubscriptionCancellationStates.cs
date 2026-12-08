namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>Whether the provider has canceled a subscription (<see cref="IBillingProvider.GetSubscriptionStateAsync" />).</summary>
public enum SubscriptionCancellationStates
{
    /// <summary>Still running at the provider, in whatever state: it may charge again.</summary>
    NotCanceled,

    /// <summary>Canceled at the provider: it takes no further payment.</summary>
    Canceled
}
