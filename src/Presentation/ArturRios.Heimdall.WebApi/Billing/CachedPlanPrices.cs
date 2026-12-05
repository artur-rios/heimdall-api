using ArturRios.Heimdall.Shared.Billing;

namespace ArturRios.Heimdall.WebApi.Billing;

/// <summary>
///     <see cref="IPlanPrices" /> over the payment provider, kept in memory: a read that succeeded is served for an
///     hour, one that failed for a minute, and only one fetch runs at a time (FR-BI-13). A failure serves the last good
///     prices, or none when there never were any. Nothing is fetched until the first call.
/// </summary>
/// <remarks>
///     A singleton, while the provider is transient (its client is typed), so the provider is resolved from a scope of
///     its own for each fetch.
/// </remarks>
public sealed class CachedPlanPrices(IServiceScopeFactory scopes, TimeProvider clock, ILogger<CachedPlanPrices> logger)
    : IPlanPrices
{
    public static readonly TimeSpan SuccessLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan FailureLifetime = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Snapshot? _snapshot;

    public async Task<IReadOnlyList<PlanPrice>> GetAsync(CancellationToken ct)
    {
        if (Fresh() is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync(ct);

        try
        {
            // Another caller may have fetched while this one waited.
            if (Fresh() is { } fetched)
            {
                return fetched;
            }

            return await FetchAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private IReadOnlyList<PlanPrice>? Fresh() =>
        _snapshot is { } snapshot && clock.GetUtcNow() < snapshot.ValidUntil ? snapshot.Prices : null;

    private async Task<IReadOnlyList<PlanPrice>> FetchAsync(CancellationToken ct)
    {
        BillingResult<IReadOnlyList<PlanPrice>> result;

        try
        {
            using var scope = scopes.CreateScope();
            result = await scope.ServiceProvider.GetRequiredService<IBillingProvider>().GetPricesAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Reading the plan prices failed.");
            result = BillingResult<IReadOnlyList<PlanPrice>>.Unavailable();
        }

        var now = clock.GetUtcNow();

        if (result is { Outcome: BillingOutcomes.Ok, Value: { } prices })
        {
            _snapshot = new Snapshot(prices, now + SuccessLifetime);

            return prices;
        }

        // Billing off answers Unavailable every time; only a configured provider's failure is worth a line.
        logger.LogWarning("The payment provider did not answer the plan prices ({Outcome}).", result.Outcome);
        var lastGood = _snapshot?.Prices ?? [];
        _snapshot = new Snapshot(lastGood, now + FailureLifetime);

        return lastGood;
    }

    private sealed record Snapshot(IReadOnlyList<PlanPrice> Prices, DateTimeOffset ValidUntil);
}
