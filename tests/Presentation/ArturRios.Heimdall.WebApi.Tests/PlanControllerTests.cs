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
// when it answers and with null prices when billing is off or the provider is down. No test reaches a provider.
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

    [FunctionalFact]
    public async Task GivenBillingOff_WhenListed_ThenThreePlansWithLimitsAndNoPrices()
    {
        _ = db;
        using var host = WebApiHost<Program>.Start(new WebApiHostOptions { EnvironmentName = "local" });

        var (status, plans) = await ListAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        AssertLimits(plans);
        Assert.All(plans, plan =>
        {
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("monthlyPrice").ValueKind);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("yearlyPrice").ValueKind);
        });
    }

    [FunctionalFact]
    public async Task GivenProviderPrices_WhenListed_ThenEachPlanHasItsMonthlyAndYearlyPrice()
    {
        _ = db;
        var fake = new FakeBillingProvider
        {
            PricesResult = BillingResult<IReadOnlyList<Price>>.Ok(
            [
                TestBilling.Price("starter", BillingCycles.Monthly, 900, "USD"),
                TestBilling.Price("starter", BillingCycles.Yearly, 9000, "USD"),
                TestBilling.Price("growth", BillingCycles.Monthly, 2900, "USD"),
                TestBilling.Price("growth", BillingCycles.Yearly, 29000, "USD"),
                TestBilling.Price("scale", BillingCycles.Monthly, 7900, "USD"),
                TestBilling.Price("scale", BillingCycles.Yearly, 79000, "USD")
            ])
        };
        using var host = StartBillingHost(fake);

        var (status, plans) = await ListAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        AssertLimits(plans);
        long[][] expected = [[900, 9000], [2900, 29000], [7900, 79000]];
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(expected[i][0], plans[i].GetProperty("monthlyPrice").GetProperty("amount").GetInt64());
            Assert.Equal(expected[i][1], plans[i].GetProperty("yearlyPrice").GetProperty("amount").GetInt64());
            Assert.Equal("USD", plans[i].GetProperty("monthlyPrice").GetProperty("currencyCode").GetString());
            Assert.Equal("USD", plans[i].GetProperty("yearlyPrice").GetProperty("currencyCode").GetString());
        }
    }

    [FunctionalFact]
    public async Task GivenTheProviderUnavailable_WhenListed_ThenLimitsWithNullPrices()
    {
        _ = db;
        var fake = new FakeBillingProvider { PricesResult = BillingResult<IReadOnlyList<Price>>.Unavailable() };
        using var host = StartBillingHost(fake);

        var (status, plans) = await ListAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        AssertLimits(plans);
        Assert.All(plans, plan =>
        {
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("monthlyPrice").ValueKind);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("yearlyPrice").ValueKind);
        });
    }
}
