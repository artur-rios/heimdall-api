using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Billing;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.WebApi.Tests;

public class CachedPlanPricesTests
{
    private static readonly IReadOnlyList<PlanPrice> s_prices = [new("starter", BillingCycles.Monthly, 900, "USD")];

    private static (CachedPlanPrices Cache, FakeBillingProvider Provider, ManualTimeProvider Clock) Build()
    {
        var provider = new FakeBillingProvider { PricesResult = BillingResult<IReadOnlyList<PlanPrice>>.Ok(s_prices) };
        var services = new ServiceCollection();
        services.AddTransient<IBillingProvider>(_ => provider);
        var clock = new ManualTimeProvider();
        var cache = new CachedPlanPrices(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<CachedPlanPrices>.Instance);

        return (cache, provider, clock);
    }

    [UnitFact]
    public async Task GivenACachedRead_WhenAskedWithinAnHour_ThenTheProviderIsNotCalledAgain()
    {
        var (cache, provider, clock) = Build();
        await cache.GetAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(59));
        var prices = await cache.GetAsync(CancellationToken.None);

        Assert.Equal(1, provider.PriceReads);
        Assert.Equal(s_prices, prices);
    }

    [UnitFact]
    public async Task GivenAnHourPassed_WhenAsked_ThenTheProviderIsCalledAgain()
    {
        var (cache, provider, clock) = Build();
        await cache.GetAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromHours(1));
        await cache.GetAsync(CancellationToken.None);

        Assert.Equal(2, provider.PriceReads);
    }

    [UnitFact]
    public async Task GivenAFailureAfterASuccess_WhenAsked_ThenTheLastGoodPricesAreServed()
    {
        var (cache, provider, clock) = Build();
        await cache.GetAsync(CancellationToken.None);
        provider.PricesResult = BillingResult<IReadOnlyList<PlanPrice>>.Unavailable();

        clock.Advance(TimeSpan.FromHours(1));
        var prices = await cache.GetAsync(CancellationToken.None);

        Assert.Equal(2, provider.PriceReads);
        Assert.Equal(s_prices, prices);
    }

    [UnitFact]
    public async Task GivenAFailure_WhenAskedWithinAMinute_ThenTheProviderIsNotCalledAgain()
    {
        var (cache, provider, clock) = Build();
        provider.PricesResult = BillingResult<IReadOnlyList<PlanPrice>>.Unavailable();
        var first = await cache.GetAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(59));
        var second = await cache.GetAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.GetAsync(CancellationToken.None);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Equal(2, provider.PriceReads);
    }

    [UnitFact]
    public async Task GivenConcurrentReads_WhenTheCacheIsEmpty_ThenTheProviderIsCalledOnce()
    {
        var (cache, provider, _) = Build();

        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => cache.GetAsync(CancellationToken.None))));

        Assert.Equal(1, provider.PriceReads);
        Assert.All(results, prices => Assert.Equal(s_prices, prices));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
