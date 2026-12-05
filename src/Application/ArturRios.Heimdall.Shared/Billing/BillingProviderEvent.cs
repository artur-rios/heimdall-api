using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>
///     A subscription as the provider reports it. <paramref name="PlanCode" /> is null when the provider doesn't
///     recognise the price.
/// </summary>
public sealed record ProviderSubscription(
    string Id,
    string? CustomerId,
    SubscriptionStates State,
    string? PlanCode,
    BillingCycles? Cycle,
    DateTime? PeriodEndsAt,
    Guid? AccountId);

/// <summary>One event of the provider's webhook, neutral: <paramref name="Subscription" /> is null for an event that is not about one.</summary>
public sealed record BillingProviderEvent(
    string EventId,
    string EventType,
    DateTime OccurredAt,
    ProviderSubscription? Subscription);
