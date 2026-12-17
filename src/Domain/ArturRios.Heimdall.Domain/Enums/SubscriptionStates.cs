namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>
///     What a payment provider says about a subscription, in the provider's own terms mapped to four: it is paid, a
///     payment is overdue, the provider suspended it, or it has ended.
/// </summary>
public enum SubscriptionStates
{
    /// <summary>Paid and running.</summary>
    Active,

    /// <summary>A payment is overdue.</summary>
    PastDue,

    /// <summary>
    ///     The provider gave up on the payment, or a dispute was lost: no longer paid, but not yet ended (an unpaid
    ///     subscription, kept until it is canceled). Not persisted.
    /// </summary>
    Suspended,

    /// <summary>Canceled or paused: no longer running.</summary>
    Ended
}
