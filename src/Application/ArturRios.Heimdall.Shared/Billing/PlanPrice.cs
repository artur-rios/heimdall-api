using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>A plan's price for one cycle, with the amount in minor units (cents) of the currency.</summary>
public sealed record PlanPrice(string PlanCode, BillingCycles Cycle, long Amount, string CurrencyCode);
