using BillingCycle = ArturRios.Billing.BillingCycles;
using DomainCycle = ArturRios.Heimdall.Domain.Enums.BillingCycles;

namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>
///     Converts between the billing cycle Heimdall stores on an account and the one the billing package speaks: the
///     two enums hold the same values, and the domain keeps its own so the persisted column never depends on a
///     package.
/// </summary>
public static class BillingCycleMapping
{
    /// <summary>The package's cycle for <paramref name="cycle" />.</summary>
    public static BillingCycle ToBilling(this DomainCycle cycle) => cycle switch
    {
        DomainCycle.Monthly => BillingCycle.Monthly,
        DomainCycle.Yearly => BillingCycle.Yearly,
        _ => throw new ArgumentOutOfRangeException(nameof(cycle), cycle, "Unknown billing cycle.")
    };

    /// <summary>The domain's cycle for <paramref name="cycle" />.</summary>
    public static DomainCycle ToDomain(this BillingCycle cycle) => cycle switch
    {
        BillingCycle.Monthly => DomainCycle.Monthly,
        BillingCycle.Yearly => DomainCycle.Yearly,
        _ => throw new ArgumentOutOfRangeException(nameof(cycle), cycle, "Unknown billing cycle.")
    };
}
