using ArturRios.Billing;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Billing;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using BillingCycles = ArturRios.Billing.BillingCycles;

namespace ArturRios.Heimdall.WebApi.Tests;

public class CachedPlanPricesTests
{
    private static readonly IReadOnlyList<Price> s_prices = [new("starter", BillingCycles.Monthly, [new PriceAmount(900, "USD")])];

    private sealed class CountingLogger : ILogger<CachedPlanPrices>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings++;
            }
        }
    }

    private static (CachedPlanPrices Cache, FakeBillingProvider Provider, ManualTimeProvider Clock) Build(
        bool billingOn = true, ILogger<CachedPlanPrices>? logger = null)
    {
        var provider = new FakeBillingProvider { PricesResult = BillingResult<IReadOnlyList<Price>>.Ok(s_prices) };
        var services = new ServiceCollection();
        services.AddTransient<IBillingProvider>(_ => provider);
        var clock = new ManualTimeProvider();
        var cache = new CachedPlanPrices(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            billingOn ? new BillingOptions { Provider = BillingOptions.FakeProvider } : new BillingOptions(),
            clock,
            logger ?? NullLogger<CachedPlanPrices>.Instance);

        return (cache, provider, clock);
    }

    [UnitFact]
    public async Task GivenBillingOff_WhenAsked_ThenNoPricesWithoutAskingTheProviderOrWarning()
    {
        // Given
        var logger = new CountingLogger();
        var (cache, provider, _) = Build(billingOn: false, logger);

        // When
        var prices = await cache.GetAsync(CancellationToken.None);

        // Then
        Assert.Empty(prices);
        Assert.Equal(0, provider.PriceReads);
        Assert.Equal(0, logger.Warnings);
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
        provider.PricesResult = BillingResult<IReadOnlyList<Price>>.Unavailable();

        clock.Advance(TimeSpan.FromHours(1));
        var prices = await cache.GetAsync(CancellationToken.None);

        Assert.Equal(2, provider.PriceReads);
        Assert.Equal(s_prices, prices);
    }

    [UnitFact]
    public async Task GivenAFailure_WhenAskedWithinAMinute_ThenTheProviderIsNotCalledAgain()
    {
        var (cache, provider, clock) = Build();
        provider.PricesResult = BillingResult<IReadOnlyList<Price>>.Unavailable();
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
