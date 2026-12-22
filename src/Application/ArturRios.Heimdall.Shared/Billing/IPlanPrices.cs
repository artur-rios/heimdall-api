using ArturRios.Billing;

namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>
///     The prices the payment provider charges, as the public plan list shows them (FR-BI-13). Read lazily and kept
///     for a while, so most page views don't ask the provider; the first read and each refresh wait for it, bounded by
///     the provider's timeout. With billing off the provider is never asked.
/// </summary>
public interface IPlanPrices
{
    /// <summary>
    ///     Every plan's price per cycle: the last good answer of the provider, or empty when billing is off or the
    ///     provider has never answered.
    /// </summary>
    Task<IReadOnlyList<Price>> GetAsync(CancellationToken ct);
}
