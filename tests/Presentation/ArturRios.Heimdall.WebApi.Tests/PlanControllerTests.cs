using System.Net;
using System.Text.Json;
using ArturRios.Billing;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.Extensions.DependencyInjection;
using BillingCycles = ArturRios.Heimdall.Domain.Enums.BillingCycles;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for GET /api/plans (FR-BI-13): public, the public plans by size, each with the provider's prices
// for each cycle in every currency it sells, and with empty price lists when billing is off or the provider is down.
// No test reaches a provider.
[Collection(nameof(FunctionalCollection))]
public class PlanControllerTests(PostgresFixture db)
{
    private const string Route = "/api/plans";

    private static WebApiHost<Program> StartBillingHost(FakeBillingProvider fake) =>
        WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services => services.AddSingleton<IBillingProvider>(fake)
        }.Enable());

    private static async Task<(HttpStatusCode Status, JsonElement[] Plans)> ListAsync(WebApiHost<Program> host)
    {
        var response = await host.Client.GetAsync(Route);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var plans = document.RootElement.GetProperty("data").EnumerateArray().Select(x => x.Clone()).ToArray();

        return (response.StatusCode, plans);
    }

    private static void AssertLimits(JsonElement[] plans)
    {
        Assert.Equal(["starter", "growth", "scale"], plans.Select(x => x.GetProperty("code").GetString()));
        Assert.All(plans, plan =>
        {
            Assert.False(string.IsNullOrWhiteSpace(plan.GetProperty("name").GetString()));
            Assert.True(plan.GetProperty("maxScopes").GetInt32() > 0);
            Assert.True(plan.GetProperty("maxUsers").GetInt32() > 0);
        });
        Assert.True(plans[0].GetProperty("maxScopes").GetInt32() < plans[1].GetProperty("maxScopes").GetInt32());
        Assert.True(plans[1].GetProperty("maxScopes").GetInt32() < plans[2].GetProperty("maxScopes").GetInt32());
    }

    private static (long Amount, string CurrencyCode)[] Prices(JsonElement plan, string property) =>
        [.. plan.GetProperty(property).EnumerateArray()
            .Select(x => (x.GetProperty("amount").GetInt64(), x.GetProperty("currencyCode").GetString()!))];

    private static IReadOnlyList<Price> EveryPlanIn(params (long Amount, string CurrencyCode)[] amounts) =>
    [
        .. new[] { "starter", "growth", "scale" }.SelectMany(code => new[]
        {
            TestBilling.Price(code, BillingCycles.Monthly, amounts),
            TestBilling.Price(code, BillingCycles.Yearly, [.. amounts.Select(x => (x.Amount * 10, x.CurrencyCode))])
        })
    ];

    // FR-BI-13: Moneta prices a plan in several currencies; each cycle lists them all, by currency code.
    [FunctionalFact]
    public async Task GivenPricesInBrlAndUsd_WhenPlansListed_ThenEachCycleListsBoth()
    {
        _ = db;
        var fake = new FakeBillingProvider
        {
            PricesResult = BillingResult<IReadOnlyList<Price>>.Ok(
            [
                TestBilling.Price("starter", BillingCycles.Monthly, (490, "USD"), (2900, "BRL")),
                TestBilling.Price("starter", BillingCycles.Yearly, (4900, "USD"), (29000, "BRL")),
                TestBilling.Price("growth", BillingCycles.Monthly, (990, "USD"), (4900, "BRL")),
                TestBilling.Price("growth", BillingCycles.Yearly, (9900, "USD"), (49000, "BRL")),
                TestBilling.Price("scale", BillingCycles.Monthly, (1990, "USD"), (9900, "BRL")),
                TestBilling.Price("scale", BillingCycles.Yearly, (19900, "USD"), (99000, "BRL"))
            ])
        };
        using var host = StartBillingHost(fake);

        var (status, plans) = await ListAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        AssertLimits(plans);
        Assert.Equal([(2900L, "BRL"), (490L, "USD")], Prices(plans[0], "monthlyPrices"));
        Assert.Equal([(4900L, "BRL"), (990L, "USD")], Prices(plans[1], "monthlyPrices"));
        Assert.Equal([(49000L, "BRL"), (9900L, "USD")], Prices(plans[1], "yearlyPrices"));
        Assert.Equal([(99000L, "BRL"), (19900L, "USD")], Prices(plans[2], "yearlyPrices"));
    }

    [FunctionalFact]
    public async Task GivenPriceInOneCurrency_WhenPlansListed_ThenOneElementList()
    {
        _ = db;
        var fake = new FakeBillingProvider
        {
            PricesResult = BillingResult<IReadOnlyList<Price>>.Ok(EveryPlanIn((4900, "BRL")))
        };
        using var host = StartBillingHost(fake);

        var (status, plans) = await ListAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.All(plans, plan =>
        {
            Assert.Equal([(4900L, "BRL")], Prices(plan, "monthlyPrices"));
            Assert.Equal([(49000L, "BRL")], Prices(plan, "yearlyPrices"));
        });
    }

    [FunctionalFact]
    public async Task GivenBillingOff_WhenPlansListed_ThenEmptyListsAndLimits()
    {
        _ = db;
        using var host = WebApiHost<Program>.Start(new WebApiHostOptions { EnvironmentName = "local" });

        var (status, plans) = await ListAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        AssertLimits(plans);
        Assert.All(plans, plan =>
        {
            Assert.Empty(Prices(plan, "monthlyPrices"));
            Assert.Empty(Prices(plan, "yearlyPrices"));
        });
    }

    [FunctionalFact]
    public async Task GivenProviderUnavailable_WhenPlansListed_ThenEmptyLists()
    {
        _ = db;
        var fake = new FakeBillingProvider { PricesResult = BillingResult<IReadOnlyList<Price>>.Unavailable() };
        using var host = StartBillingHost(fake);

        var (status, plans) = await ListAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        AssertLimits(plans);
        Assert.All(plans, plan =>
        {
            Assert.Empty(Prices(plan, "monthlyPrices"));
            Assert.Empty(Prices(plan, "yearlyPrices"));
        });
    }
}
