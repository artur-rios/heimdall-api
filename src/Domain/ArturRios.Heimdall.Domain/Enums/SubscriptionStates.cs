namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>
///     What a payment provider says about a subscription, in the provider's own terms mapped to three: it is paid, a
///     payment is overdue, or it has ended.
/// </summary>
public enum SubscriptionStates
{
    /// <summary>Paid and running.</summary>
    Active,

    /// <summary>A payment is overdue.</summary>
    PastDue,

    /// <summary>Canceled or paused: no longer running.</summary>
    Ended
}
