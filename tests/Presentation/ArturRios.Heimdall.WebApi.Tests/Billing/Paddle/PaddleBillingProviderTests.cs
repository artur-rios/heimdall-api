using System.Net;
using System.Text.Json;
using ArturRios.Heimdall.Billing.Paddle;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Tests.Billing.Paddle.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle;

public class PaddleBillingProviderTests
{
    private static PaddleBillingProvider Provider(PaddleStub stub) =>
        new(stub.Client(), PaddleStub.Options);

    [UnitFact]
    public void GivenThePaddleProvider_WhenNamed_ThenItIsPaddle()
    {
        Assert.Equal("paddle", Provider(new PaddleStub()).Name);
    }

    [UnitFact]
    public async Task GivenGrowthYearly_WhenCheckingOut_ThenGrowthsYearlyPriceIsSent()
    {
        var stub = new PaddleStub(response:
            "{\"data\":{\"id\":\"txn_01\",\"checkout\":{\"url\":\"https://checkout.example.com/checkout?_ptxn=txn_01\"}}}");

        var result = await Provider(stub).CreateCheckoutAsync(
            new CheckoutRequest("growth", BillingCycles.Yearly, PaddleEvents.AccountId, null), CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal("txn_01", result.Value?.Id);
        using var body = JsonDocument.Parse(stub.Content!);
        Assert.Equal(PaddleEvents.GrowthYearly, body.RootElement.GetProperty("items")[0].GetProperty("price_id").GetString());
    }

    [UnitFact]
    public async Task GivenAPaidTransaction_WhenItsCheckoutStateIsRead_ThenPaid()
    {
        var stub = new PaddleStub(response: "{\"data\":{\"id\":\"txn_01\",\"status\":\"completed\"}}");

        var result = await Provider(stub).GetCheckoutStateAsync("txn_01", CancellationToken.None);

        Assert.Equal(CheckoutStates.Paid, result.Value);
        Assert.Equal("https://sandbox-api.paddle.com/transactions/txn_01", stub.Uri?.ToString());
    }

    [UnitFact]
    public async Task GivenACanceledSubscription_WhenItsStateIsRead_ThenCanceled()
    {
        var stub = new PaddleStub(response: "{\"data\":{\"id\":\"sub_01\",\"status\":\"canceled\"}}");

        var result = await Provider(stub).GetSubscriptionStateAsync("sub_01", CancellationToken.None);

        Assert.Equal(SubscriptionCancellationStates.Canceled, result.Value);
        Assert.Equal("https://sandbox-api.paddle.com/subscriptions/sub_01", stub.Uri?.ToString());
    }

    [UnitFact]
    public async Task GivenAnOpenTransaction_WhenItsCheckoutIsCanceled_ThenPaddleIsAskedToCancelIt()
    {
        var stub = new PaddleStub(response: "{\"data\":{\"id\":\"txn_01\",\"status\":\"canceled\"}}");

        var result = await Provider(stub).CancelCheckoutAsync("txn_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal(HttpMethod.Patch, stub.Method);
    }

    [UnitFact]
    public async Task GivenScaleMonthly_WhenChangingPlan_ThenScalesMonthlyPriceIsSent()
    {
        var stub = new PaddleStub(response: "{\"data\":{}}");

        var result = await Provider(stub).ChangePlanAsync("sub_01", "scale", BillingCycles.Monthly, CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.True(result.Value);
        using var body = JsonDocument.Parse(stub.Content!);
        Assert.Equal("pri_01m93kr3tq0z39y4nabk80b7dv", body.RootElement.GetProperty("items")[0].GetProperty("price_id").GetString());
    }

    [UnitFact]
    public async Task GivenAPaddleRefusal_WhenChangingPlan_ThenItIsRejectedWithTheCode()
    {
        var stub = new PaddleStub(HttpStatusCode.Conflict, "{\"error\":{\"code\":\"conflict\"}}");

        var result = await Provider(stub).ChangePlanAsync("sub_01", "scale", BillingCycles.Monthly, CancellationToken.None);

        Assert.Equal(BillingOutcomes.Rejected, result.Outcome);
        Assert.Equal("conflict", result.ErrorCode);
    }

    [UnitFact]
    public async Task GivenACustomer_WhenOpeningThePortal_ThenTheOverviewIsReturned()
    {
        var stub = new PaddleStub(response:
            "{\"data\":{\"urls\":{\"general\":{\"overview\":\"https://customer-portal.paddle.com/cpl_01\"}}}}");

        var result = await Provider(stub).CreatePortalSessionAsync("ctm_01", "sub_01", CancellationToken.None);

        Assert.Equal("https://customer-portal.paddle.com/cpl_01", result.Value?.ToString());
    }

    [UnitFact]
    public async Task GivenPrices_WhenRead_ThenTheyAreAnsweredByPlanCodeAndCycle()
    {
        var stub = new PaddleStub(response:
            "{\"data\":[{\"id\":\"pri_01m93kr35fyn7ernhgrqr2fm5n\",\"unit_price\":{\"amount\":\"4900\",\"currency_code\":\"USD\"}},"
            + "{\"id\":\"pri_01m93kr3c64ffsbq77j3h2vcyq\",\"unit_price\":{\"amount\":\"49000\",\"currency_code\":\"USD\"}},"
            + "{\"id\":\"pri_not_ours\",\"unit_price\":{\"amount\":\"1\",\"currency_code\":\"USD\"}}]}");

        var result = await Provider(stub).GetPricesAsync(CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal(
            [new PlanPrice("growth", BillingCycles.Monthly, 4900, "USD"), new PlanPrice("growth", BillingCycles.Yearly, 49000, "USD")],
            result.Value);
        // It asks for the six configured ids.
        var ids = Uri.UnescapeDataString(stub.Uri!.Query).Split("id=")[1].Split('&')[0].Split(',');
        Assert.Equal(6, ids.Length);
        Assert.Contains(PaddleEvents.StarterMonthly, ids);
    }

    [UnitFact]
    public void GivenASignedEvent_WhenReadThroughThePort_ThenItIsAnEvent()
    {
        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var body = PaddleEvents.Subscription();

        var reading = Provider(new PaddleStub()).ReadWebhook(PaddleEvents.Headers(body, now), body, now);

        Assert.IsType<WebhookReading.Event>(reading);
    }
}
