namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>
///     The prices the payment provider charges, as the public plan list shows them (FR-BI-13). Read lazily and kept
///     for a while, so a page view never waits on the provider.
/// </summary>
public interface IPlanPrices
{
    /// <summary>
    ///     Every plan's price per cycle: the last good answer of the provider, or empty when billing is off or the
    ///     provider has never answered.
    /// </summary>
    Task<IReadOnlyList<PlanPrice>> GetAsync(CancellationToken ct);
}
