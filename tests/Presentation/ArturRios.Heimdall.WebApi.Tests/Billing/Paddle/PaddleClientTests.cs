using System.Net;
using System.Text.Json;
using ArturRios.Heimdall.Billing.Paddle;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Tests.Billing.Paddle.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle;

// Paddle's calls, over a stub handler: no test reaches Paddle.
public class PaddleClientTests
{
    private const string CheckoutResponse =
        "{\"data\":{\"id\":\"txn_01\",\"checkout\":{\"url\":\"https://checkout.example.com/checkout?_ptxn=txn_01\"}}}";

    private const string PortalResponse =
        "{\"data\":{\"urls\":{\"general\":{\"overview\":\"https://customer-portal.paddle.com/cpl_01\"}}}}";

    private const string PricesResponse =
        "{\"data\":[{\"id\":\"pri_a\",\"unit_price\":{\"amount\":\"2900\",\"currency_code\":\"USD\"}},"
        + "{\"id\":\"pri_b\",\"unit_price\":{\"amount\":\"29000\",\"currency_code\":\"USD\"}}]}";

    private static readonly Guid s_account = PaddleEvents.AccountId;

    private sealed class CapturingLogger : ILogger<PaddleClient>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add($"{formatter(state, exception)} {exception}");
    }

    [UnitFact]
    public async Task GivenACheckout_WhenSent_ThenItCallsPaddleWithTheBodyAndKey()
    {
        var stub = new PaddleStub(response: CheckoutResponse);

        await stub.Client().CreateCheckoutAsync("pri_a", s_account, null, CancellationToken.None);

        Assert.Equal(HttpMethod.Post, stub.Method);
        Assert.Equal("https://sandbox-api.paddle.com/transactions", stub.Uri?.ToString());
        Assert.Equal($"Bearer {PaddleStub.ApiKey}", stub.Authorization);
        using var body = JsonDocument.Parse(stub.Content!);
        var root = body.RootElement;
        Assert.Equal("pri_a", root.GetProperty("items")[0].GetProperty("price_id").GetString());
        Assert.Equal(1, root.GetProperty("items")[0].GetProperty("quantity").GetInt32());
        Assert.Equal(s_account.ToString(), root.GetProperty("custom_data").GetProperty("customerAccountId").GetString());
        Assert.Equal(PaddleEvents.Proof(s_account), root.GetProperty("custom_data").GetProperty("customerAccountProof").GetString());
        Assert.Equal("https://checkout.example.com/checkout", root.GetProperty("checkout").GetProperty("url").GetString());
        Assert.False(root.TryGetProperty("customer_id", out _));
    }

    [UnitFact]
    public async Task GivenACheckout_WhenSent_ThenTheAccountsProofIsPinned()
    {
        // Given — the proof of a fixed account under the fixed placeholder secret, so a change of derivation shows
        var stub = new PaddleStub(response: CheckoutResponse);
        var account = Guid.Parse("00000000-0000-0000-0000-000000000001");

        // When
        await stub.Client().CreateCheckoutAsync("pri_a", account, null, CancellationToken.None);

        // Then
        using var body = JsonDocument.Parse(stub.Content!);
        var proof = body.RootElement.GetProperty("custom_data").GetProperty("customerAccountProof").GetString();
        Assert.Equal(PaddleEvents.Proof(account), proof);
        Assert.Matches("^[0-9a-f]{64}$", proof);
    }

    [UnitFact]
    public async Task GivenAKnownCustomer_WhenCheckingOut_ThenTheCustomerIdIsSent()
    {
        var stub = new PaddleStub(response: CheckoutResponse);

        await stub.Client().CreateCheckoutAsync("pri_a", s_account, "ctm_01", CancellationToken.None);

        using var body = JsonDocument.Parse(stub.Content!);
        Assert.Equal("ctm_01", body.RootElement.GetProperty("customer_id").GetString());
    }

    [UnitFact]
    public async Task GivenAPlanChange_WhenSent_ThenItCallsPaddleWithTheBodyAndKey()
    {
        var stub = new PaddleStub(response: "{\"data\":{\"status\":\"active\"}}");

        var result = await stub.Client().ChangePlanAsync("sub_01", "pri_b", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal(HttpMethod.Patch, stub.Method);
        Assert.Equal("https://sandbox-api.paddle.com/subscriptions/sub_01", stub.Uri?.ToString());
        Assert.Equal($"Bearer {PaddleStub.ApiKey}", stub.Authorization);
        using var body = JsonDocument.Parse(stub.Content!);
        Assert.Equal("pri_b", body.RootElement.GetProperty("items")[0].GetProperty("price_id").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("items")[0].GetProperty("quantity").GetInt32());
        Assert.Equal("prorated_immediately", body.RootElement.GetProperty("proration_billing_mode").GetString());
    }

    [UnitFact]
    public async Task GivenASubscription_WhenCanceled_ThenPaddleIsAskedToCancelImmediately()
    {
        var stub = new PaddleStub(response: "{\"data\":{\"status\":\"canceled\"}}");

        var result = await stub.Client().CancelSubscriptionAsync("sub_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal(HttpMethod.Post, stub.Method);
        Assert.Equal("https://sandbox-api.paddle.com/subscriptions/sub_01/cancel", stub.Uri?.ToString());
        Assert.Equal($"Bearer {PaddleStub.ApiKey}", stub.Authorization);
        using var body = JsonDocument.Parse(stub.Content!);
        Assert.Equal("immediately", body.RootElement.GetProperty("effective_from").GetString());
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task GivenPaddleAnswers5xx_WhenCanceling_ThenUnavailable(HttpStatusCode status)
    {
        var result = await new PaddleStub(status).Client().CancelSubscriptionAsync("sub_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenPaddleRejects_WhenCanceling_ThenRejectedWithItsCode()
    {
        var stub = new PaddleStub(HttpStatusCode.BadRequest, "{\"error\":{\"type\":\"request_error\",\"code\":\"subscription_is_canceled_action_invalid\"}}");

        var result = await stub.Client().CancelSubscriptionAsync("sub_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Rejected, result.Outcome);
        Assert.Equal("subscription_is_canceled_action_invalid", result.ErrorCode);
    }

    [UnitFact]
    public async Task GivenAPortalSession_WhenSent_ThenItCallsPaddleWithTheBodyAndKey()
    {
        var stub = new PaddleStub(response: PortalResponse);

        await stub.Client().CreatePortalSessionAsync("ctm_01", "sub_01", CancellationToken.None);

        Assert.Equal(HttpMethod.Post, stub.Method);
        Assert.Equal("https://sandbox-api.paddle.com/customers/ctm_01/portal-sessions", stub.Uri?.ToString());
        Assert.Equal($"Bearer {PaddleStub.ApiKey}", stub.Authorization);
        using var body = JsonDocument.Parse(stub.Content!);
        Assert.Equal("sub_01", body.RootElement.GetProperty("subscription_ids")[0].GetString());
    }

    [UnitFact]
    public async Task GivenAPortalSessionWithoutASubscription_WhenSent_ThenTheBodyIsEmpty()
    {
        var stub = new PaddleStub(response: PortalResponse);

        await stub.Client().CreatePortalSessionAsync("ctm_01", null, CancellationToken.None);

        Assert.Equal("{}", stub.Content);
    }

    [UnitFact]
    public async Task GivenPrices_WhenSent_ThenItCallsPaddleWithTheIdsAndKey()
    {
        var stub = new PaddleStub(response: PricesResponse);

        await stub.Client().GetPricesAsync(["pri_a", "pri_b"], CancellationToken.None);

        Assert.Equal(HttpMethod.Get, stub.Method);
        Assert.Equal("/prices", stub.Uri?.AbsolutePath);
        Assert.Equal("?id=pri_a,pri_b&per_page=50", Uri.UnescapeDataString(stub.Uri!.Query));
        Assert.Equal($"Bearer {PaddleStub.ApiKey}", stub.Authorization);
    }

    [UnitFact]
    public async Task GivenATransactionResponse_WhenCheckingOut_ThenTheCheckoutUrlIsReturned()
    {
        var result = await new PaddleStub(response: CheckoutResponse).Client()
            .CreateCheckoutAsync("pri_a", s_account, null, CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal("txn_01", result.Value?.Id);
        Assert.Equal("https://checkout.example.com/checkout?_ptxn=txn_01", result.Value?.Url.ToString());
    }

    [UnitFact]
    public async Task GivenATransactionResponseWithoutAnId_WhenCheckingOut_ThenUnavailable()
    {
        // Given — without the id, a later checkout could not ask about this one
        var stub = new PaddleStub(response:
            "{\"data\":{\"checkout\":{\"url\":\"https://checkout.example.com/checkout?_ptxn=txn_01\"}}}");

        var result = await stub.Client().CreateCheckoutAsync("pri_a", s_account, null, CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenATransaction_WhenItsStateIsRead_ThenItCallsPaddleWithTheIdAndKey()
    {
        var stub = new PaddleStub(response: "{\"data\":{\"id\":\"txn_01\",\"status\":\"ready\"}}");

        await stub.Client().GetCheckoutStateAsync("txn_01", CancellationToken.None);

        Assert.Equal(HttpMethod.Get, stub.Method);
        Assert.Equal("https://sandbox-api.paddle.com/transactions/txn_01", stub.Uri?.ToString());
        Assert.Equal($"Bearer {PaddleStub.ApiKey}", stub.Authorization);
        Assert.Null(stub.Content);
    }

    [UnitTheory]
    [InlineData("draft", CheckoutStates.Open)]
    [InlineData("ready", CheckoutStates.Open)]
    [InlineData("billed", CheckoutStates.Paid)]
    [InlineData("paid", CheckoutStates.Paid)]
    [InlineData("completed", CheckoutStates.Paid)]
    [InlineData("past_due", CheckoutStates.Paid)]
    [InlineData("canceled", CheckoutStates.Closed)]
    public async Task GivenATransactionStatus_WhenRead_ThenItIsTheNeutralState(string status, CheckoutStates expected)
    {
        var stub = new PaddleStub(response: $"{{\"data\":{{\"id\":\"txn_01\",\"status\":\"{status}\"}}}}");

        var result = await stub.Client().GetCheckoutStateAsync("txn_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal(expected, result.Value);
    }

    [UnitTheory]
    [InlineData("{\"data\":{\"id\":\"txn_01\",\"status\":\"refunded_somehow\"}}")]
    [InlineData("{\"data\":{\"id\":\"txn_01\"}}")]
    public async Task GivenATransactionStatusHeimdallDoesNotKnow_WhenRead_ThenUnavailable(string response)
    {
        // Given — a status read as closed could let a paid checkout be paid twice, so an unknown one is not guessed at
        var result = await new PaddleStub(response: response).Client()
            .GetCheckoutStateAsync("txn_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenAnUnknownTransactionStatus_WhenLogged_ThenTheStatusIsNamedAndTheIdIsNot()
    {
        var logger = new CapturingLogger();
        var client = new PaddleStub(response: "{\"data\":{\"id\":\"txn_01secret\",\"status\":\"on_hold\"}}")
            .Client(logger);

        await client.GetCheckoutStateAsync("txn_01secret", CancellationToken.None);

        var message = Assert.Single(logger.Messages);
        Assert.Contains("on_hold", message);
        Assert.Contains("/transactions/{id}", message);
        Assert.DoesNotContain("txn_01secret", message);
    }

    [UnitFact]
    public async Task GivenASubscription_WhenItsStateIsRead_ThenItCallsPaddleWithTheIdAndKey()
    {
        var stub = new PaddleStub(response: "{\"data\":{\"id\":\"sub_01\",\"status\":\"canceled\"}}");

        await stub.Client().GetSubscriptionStateAsync("sub_01", CancellationToken.None);

        Assert.Equal(HttpMethod.Get, stub.Method);
        Assert.Equal("https://sandbox-api.paddle.com/subscriptions/sub_01", stub.Uri?.ToString());
        Assert.Equal($"Bearer {PaddleStub.ApiKey}", stub.Authorization);
        Assert.Null(stub.Content);
    }

    [UnitTheory]
    [InlineData("canceled", SubscriptionCancellationStates.Canceled)]
    [InlineData("active", SubscriptionCancellationStates.NotCanceled)]
    [InlineData("trialing", SubscriptionCancellationStates.NotCanceled)]
    [InlineData("past_due", SubscriptionCancellationStates.NotCanceled)]
    [InlineData("paused", SubscriptionCancellationStates.NotCanceled)]
    public async Task GivenASubscriptionStatus_WhenRead_ThenItIsTheNeutralState(
        string status, SubscriptionCancellationStates expected)
    {
        var stub = new PaddleStub(response: $"{{\"data\":{{\"id\":\"sub_01\",\"status\":\"{status}\"}}}}");

        var result = await stub.Client().GetSubscriptionStateAsync("sub_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal(expected, result.Value);
    }

    [UnitTheory]
    [InlineData("{\"data\":{\"id\":\"sub_01\",\"status\":\"something_new\"}}")]
    [InlineData("{\"data\":{\"id\":\"sub_01\"}}")]
    public async Task GivenASubscriptionStatusHeimdallDoesNotKnow_WhenRead_ThenUnavailable(string response)
    {
        // Given — read as canceled, it would suspend an account whose subscription may still charge
        var result = await new PaddleStub(response: response).Client()
            .GetSubscriptionStateAsync("sub_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GivenPaddleAnswersNon2xx_WhenASubscriptionsStateIsRead_ThenUnavailable(HttpStatusCode status)
    {
        // Given — only Paddle's word that it is canceled counts as canceled; any failure to read says nothing
        var result = await new PaddleStub(status, "{\"error\":{\"code\":\"not_found\"}}").Client()
            .GetSubscriptionStateAsync("sub_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenATransaction_WhenCanceled_ThenItPatchesItsStatusToCanceled()
    {
        var stub = new PaddleStub(response: "{\"data\":{\"id\":\"txn_01\",\"status\":\"canceled\"}}");

        var result = await stub.Client().CancelCheckoutAsync("txn_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal(HttpMethod.Patch, stub.Method);
        Assert.Equal("https://sandbox-api.paddle.com/transactions/txn_01", stub.Uri?.ToString());
        Assert.Equal($"Bearer {PaddleStub.ApiKey}", stub.Authorization);
        using var body = JsonDocument.Parse(stub.Content!);
        Assert.Equal("canceled", body.RootElement.GetProperty("status").GetString());
    }

    [UnitFact]
    public async Task GivenAPortalResponse_WhenCreated_ThenTheOverviewUrlIsReturned()
    {
        var result = await new PaddleStub(response: PortalResponse).Client()
            .CreatePortalSessionAsync("ctm_01", null, CancellationToken.None);

        Assert.Equal("https://customer-portal.paddle.com/cpl_01", result.Value?.ToString());
    }

    [UnitFact]
    public async Task GivenAPricesResponse_WhenRead_ThenAmountsAreParsedFromStrings()
    {
        var result = await new PaddleStub(response: PricesResponse).Client()
            .GetPricesAsync(["pri_a", "pri_b"], CancellationToken.None);

        Assert.Equal(BillingOutcomes.Ok, result.Outcome);
        Assert.Equal(
            [new PaddlePrice("pri_a", 2900, "USD"), new PaddlePrice("pri_b", 29000, "USD")], result.Value);
    }

    [UnitFact]
    public async Task GivenAnOkResponseThatIsNotWhatWasAsked_WhenCalled_ThenUnavailable()
    {
        var result = await new PaddleStub(response: "{\"data\":{}}").Client()
            .CreateCheckoutAsync("pri_a", s_account, null, CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenA4xxWithACode_WhenCalled_ThenRejectedWithTheCode()
    {
        var stub = new PaddleStub(HttpStatusCode.BadRequest, "{\"error\":{\"type\":\"request_error\",\"code\":\"subscription_locked_pending_changes\",\"detail\":\"x\"}}");

        var result = await stub.Client().ChangePlanAsync("sub_01", "pri_b", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Rejected, result.Outcome);
        Assert.Equal("subscription_locked_pending_changes", result.ErrorCode);
    }

    [UnitFact]
    public async Task GivenA4xxWithoutACode_WhenCalled_ThenRejectedWithNoCode()
    {
        var result = await new PaddleStub(HttpStatusCode.Forbidden, "not json").Client()
            .ChangePlanAsync("sub_01", "pri_b", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Rejected, result.Outcome);
        Assert.Null(result.ErrorCode);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task GivenA5xx_WhenCalled_ThenUnavailable(HttpStatusCode status)
    {
        var result = await new PaddleStub(status).Client().ChangePlanAsync("sub_01", "pri_b", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenATimeout_WhenCalled_ThenUnavailable()
    {
        var stub = new PaddleStub(hang: true);

        var result = await stub.Client(timeout: TimeSpan.FromMilliseconds(100))
            .CreatePortalSessionAsync("ctm_01", null, CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenANetworkFailure_WhenCalled_ThenUnavailable()
    {
        var client = new PaddleClient(
            new HttpClient(new ThrowingHandler()) { BaseAddress = new Uri("https://sandbox-api.paddle.com") },
            PaddleStub.Options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PaddleClient>.Instance);

        var result = await client.GetPricesAsync(["pri_a"], CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenTheCallerCancels_WhenCalled_ThenItIsNotSwallowed()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PaddleStub(hang: true).Client().GetPricesAsync(["pri_a"], source.Token));
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task GivenAFailure_WhenLogged_ThenNeitherTheKeyNorTheBodyIsLogged(HttpStatusCode status)
    {
        var logger = new CapturingLogger();
        const string secretBody = "{\"error\":{\"code\":\"bad_thing\",\"detail\":\"customer jane@example.com card 4242\"}}";

        await new PaddleStub(status, secretBody).Client(logger)
            .ChangePlanAsync("sub_01", "pri_b", CancellationToken.None);

        Assert.NotEmpty(logger.Messages);
        Assert.All(logger.Messages, message =>
        {
            Assert.DoesNotContain(PaddleStub.ApiKey, message);
            Assert.DoesNotContain("jane@example.com", message);
            Assert.DoesNotContain("4242", message);
            Assert.DoesNotContain(PaddleEvents.Secret, message);
        });
        Assert.Contains(logger.Messages, message => message.Contains("/subscriptions/{id}") && message.Contains(((int)status).ToString()));
    }

    [UnitTheory]
    [InlineData("subscription")]
    [InlineData("portal")]
    [InlineData("transaction-read")]
    [InlineData("transaction-cancel")]
    [InlineData("subscription-read")]
    public async Task GivenAFailureOnACallNamingAnId_WhenLogged_ThenThePathIsTemplatedWithoutTheId(string call)
    {
        // Given — a customer's or a subscription's id identifies a paying person, so it stays out of the logs
        var logger = new CapturingLogger();
        var client = new PaddleStub(HttpStatusCode.BadRequest, "{\"error\":{\"code\":\"bad_thing\"}}").Client(logger);

        // When
        switch (call)
        {
            case "subscription":
                await client.ChangePlanAsync("sub_01secret", "pri_b", CancellationToken.None);
                break;
            case "portal":
                await client.CreatePortalSessionAsync("ctm_01secret", "sub_01secret", CancellationToken.None);
                break;
            case "transaction-read":
                await client.GetCheckoutStateAsync("txn_01secret", CancellationToken.None);
                break;
            case "subscription-read":
                await client.GetSubscriptionStateAsync("sub_01secret", CancellationToken.None);
                break;
            default:
                await client.CancelCheckoutAsync("txn_01secret", CancellationToken.None);
                break;
        }

        // Then
        Assert.NotEmpty(logger.Messages);
        Assert.All(logger.Messages, message =>
        {
            Assert.DoesNotContain("sub_01secret", message);
            Assert.DoesNotContain("ctm_01secret", message);
            Assert.DoesNotContain("txn_01secret", message);
        });
        var path = call switch
        {
            "subscription" or "subscription-read" => "/subscriptions/{id}",
            "portal" => "/customers/{id}/portal-sessions",
            _ => "/transactions/{id}"
        };
        Assert.Contains(logger.Messages, message => message.Contains(path));
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }
}
