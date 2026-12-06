using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>What a checkout is for: the plan and cycle, the account paying, and the provider's customer when known.</summary>
public sealed record CheckoutRequest(string PlanCode, BillingCycles Cycle, Guid AccountId, string? CustomerId);
