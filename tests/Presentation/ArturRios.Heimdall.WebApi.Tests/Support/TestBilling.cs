using ArturRios.Billing;
using ArturRios.Heimdall.Shared.Billing;
using DomainCycle = ArturRios.Heimdall.Domain.Enums.BillingCycles;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>Builds the billing package's records from the values Heimdall's tests speak in.</summary>
public static class TestBilling
{
    /// <summary>A subscription as a provider's event carries it, its reference the account's public id.</summary>
    public static ProviderSubscription Subscription(
        string id, string? customerId, SubscriptionStates state, string? planCode, DomainCycle? cycle,
        DateTime? periodEndsAt, Guid? accountId) =>
        new()
        {
            Id = id,
            CustomerId = customerId,
            State = state,
            RawStatus = state.ToString().ToLowerInvariant(),
            PlanCode = planCode,
            Cycle = cycle?.ToBilling(),
            Quantity = 1,
            PeriodEndsAt = periodEndsAt is { } end ? new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc)) : null,
            Reference = accountId?.ToString()
        };

    /// <summary>A plan's price for one cycle in one currency.</summary>
    public static Price Price(string code, DomainCycle cycle, long amount, string currencyCode) =>
        new(code, cycle.ToBilling(), [new PriceAmount(amount, currencyCode)]);

    /// <summary>A plan's price for one cycle in several currencies, in the order given.</summary>
    public static Price Price(string code, DomainCycle cycle, params (long Amount, string CurrencyCode)[] amounts) =>
        new(code, cycle.ToBilling(), [.. amounts.Select(x => new PriceAmount(x.Amount, x.CurrencyCode))]);
}
