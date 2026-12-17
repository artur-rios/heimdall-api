using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Domain.Billing;

/// <summary>
///     What a payment provider says about a subscription at one moment, in neutral terms: the input of
///     <c>CustomerAccount.ApplySubscription</c>.
/// </summary>
/// <param name="SubscriptionId">The provider's id for the subscription.</param>
/// <param name="CustomerId">The provider's id for the paying customer, when it said one.</param>
/// <param name="State">Where the subscription stands.</param>
/// <param name="PlanId">The plan it pays for (internal id); <c>null</c> when the provider's price is unknown.</param>
/// <param name="Cycle">How often it is billed.</param>
/// <param name="PeriodEndsAt">When the period paid for ends (UTC).</param>
/// <param name="Provider">The name of the provider that said it, stored with the ids it gave.</param>
/// <param name="CancelsAtPeriodEnd">Whether it is set to cancel when its period ends.</param>
public sealed record SubscriptionSnapshot(
    string SubscriptionId,
    string? CustomerId,
    SubscriptionStates State,
    long? PlanId,
    BillingCycles? Cycle,
    DateTime? PeriodEndsAt,
    string Provider,
    bool CancelsAtPeriodEnd = false);
