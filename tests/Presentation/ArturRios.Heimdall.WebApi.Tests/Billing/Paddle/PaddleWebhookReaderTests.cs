using ArturRios.Heimdall.Billing.Paddle;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Tests.Billing.Paddle.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle;

// Rulings 8 and 10: every subscription.* event is read through data.status; anything else is an event with no
// subscription.
public class PaddleWebhookReaderTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private static readonly PaddleOptions s_options = PaddleOptions.From(key => key switch
    {
        PaddleOptions.EnvironmentVariable => "sandbox",
        PaddleOptions.ApiKeyVariable => "pdl_sdbx_apikey_placeholder",
        PaddleOptions.WebhookSecretVariable => PaddleEvents.Secret,
        PaddleOptions.CheckoutUrlVariable => "https://checkout.example.com/checkout",
        PaddleOptions.PriceIdsVariable =>
            "starter:pri_01m93kr2f9hezakmfxhg8d805s:pri_01m93kr2pqdtxcs64knwfqqjgb,"
            + "growth:pri_01m93kr35fyn7ernhgrqr2fm5n:pri_01m93kr3c64ffsbq77j3h2vcyq,"
            + "scale:pri_01m93kr3tq0z39y4nabk80b7dv:pri_01m93kr41az3cchezhrbberwwq",
        _ => null
    });

    private static WebhookReading Read(string body, Dictionary<string, string>? headers = null) =>
        new PaddleWebhookReader(s_options).Read(headers ?? PaddleEvents.Headers(body, s_now), body, s_now);

    private static ProviderSubscription SubscriptionOf(string body)
    {
        var reading = Assert.IsType<WebhookReading.Event>(Read(body));

        return Assert.IsType<ProviderSubscription>(reading.Value.Subscription);
    }

    [UnitFact]
    public void GivenASubscriptionUpdatedActive_WhenRead_ThenAnActiveSubscriptionWithPlanCycleAndPeriod()
    {
        var body = PaddleEvents.Subscription(accountId: PaddleEvents.AccountId);

        var reading = Assert.IsType<WebhookReading.Event>(Read(body));

        Assert.Equal("evt_01test", reading.Value.EventId);
        Assert.Equal("subscription.updated", reading.Value.EventType);
        Assert.Equal(new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc), reading.Value.OccurredAt);
        var subscription = Assert.IsType<ProviderSubscription>(reading.Value.Subscription);
        Assert.Equal("sub_01test", subscription.Id);
        Assert.Equal("ctm_01test", subscription.CustomerId);
        Assert.Equal(SubscriptionStates.Active, subscription.State);
        Assert.Equal("growth", subscription.PlanCode);
        Assert.Equal(BillingCycles.Yearly, subscription.Cycle);
        Assert.Equal(new DateTime(2027, 12, 5, 10, 0, 0, DateTimeKind.Utc), subscription.PeriodEndsAt);
        Assert.Equal(DateTimeKind.Utc, subscription.PeriodEndsAt?.Kind);
    }

    [UnitFact]
    public void GivenPastDue_WhenRead_ThenPastDue()
    {
        var subscription = SubscriptionOf(PaddleEvents.Subscription(status: "past_due"));

        Assert.Equal(SubscriptionStates.PastDue, subscription.State);
    }

    [UnitTheory]
    [InlineData("canceled")]
    [InlineData("paused")]
    public void GivenCanceledOrPaused_WhenRead_ThenEnded(string status)
    {
        var subscription = SubscriptionOf(PaddleEvents.Subscription(eventType: "subscription.canceled", status: status));

        Assert.Equal(SubscriptionStates.Ended, subscription.State);
    }

    [UnitFact]
    public void GivenTrialing_WhenRead_ThenActive()
    {
        var subscription = SubscriptionOf(PaddleEvents.Subscription(eventType: "subscription.created", status: "trialing"));

        Assert.Equal(SubscriptionStates.Active, subscription.State);
    }

    [UnitFact]
    public void GivenAnUnknownPriceId_WhenRead_ThenPlanCodeIsNull()
    {
        var subscription = SubscriptionOf(PaddleEvents.Subscription(priceId: "pri_unknown"));

        Assert.Null(subscription.PlanCode);
        Assert.Null(subscription.Cycle);
        Assert.Equal(SubscriptionStates.Active, subscription.State);
    }

    [UnitFact]
    public void GivenCustomData_WhenRead_ThenTheAccountIdIsRead()
    {
        Assert.Equal(PaddleEvents.AccountId, SubscriptionOf(PaddleEvents.Subscription(accountId: PaddleEvents.AccountId)).AccountId);
        Assert.Null(SubscriptionOf(PaddleEvents.Subscription()).AccountId);
    }

    [UnitFact]
    public void GivenCustomDataWithAValidProof_WhenRead_ThenTheAccountIdIsSet()
    {
        // Given
        var body = PaddleEvents.Subscription(accountId: PaddleEvents.AccountId, proof: PaddleEvents.Proof(PaddleEvents.AccountId));

        // When / Then
        Assert.Equal(PaddleEvents.AccountId, SubscriptionOf(body).AccountId);
    }

    [UnitTheory]
    [InlineData("missing")]
    [InlineData("another account's")]
    [InlineData("another secret's")]
    [InlineData("not hex")]
    [InlineData("odd-length hex")]
    [InlineData("short hex")]
    [InlineData("empty")]
    public void GivenCustomDataWithoutAValidProof_WhenRead_ThenTheAccountIdIsNull(string kind)
    {
        // Given — a stranger opening their own checkout can set any account id, but not its proof
        var victim = PaddleEvents.AccountId;
        var body = kind switch
        {
            "missing" => PaddleEvents.Subscription(accountId: victim, withProof: false),
            "another account's" => PaddleEvents.Subscription(accountId: victim, proof: PaddleEvents.Proof(Guid.NewGuid())),
            "another secret's" => PaddleEvents.Subscription(accountId: victim, proof: PaddleEvents.Proof(victim, "pdl_ntfset_other")),
            "not hex" => PaddleEvents.Subscription(accountId: victim, proof: "not-hex-at-all"),
            "odd-length hex" => PaddleEvents.Subscription(accountId: victim, proof: PaddleEvents.Proof(victim)[..63]),
            "short hex" => PaddleEvents.Subscription(accountId: victim, proof: PaddleEvents.Proof(victim)[..32]),
            _ => PaddleEvents.Subscription(accountId: victim, proof: string.Empty)
        };

        // When
        var subscription = SubscriptionOf(body);

        // Then — read, with no account: the ledger resolves it by its subscription id only
        Assert.Null(subscription.AccountId);
        Assert.Equal("sub_01test", subscription.Id);
    }

    [UnitFact]
    public void GivenAProofInUppercaseHex_WhenRead_ThenTheAccountIdIsSet()
    {
        // Given — hex decodes the same in either case
        var body = PaddleEvents.Subscription(
            accountId: PaddleEvents.AccountId, proof: PaddleEvents.Proof(PaddleEvents.AccountId).ToUpperInvariant());

        // When / Then
        Assert.Equal(PaddleEvents.AccountId, SubscriptionOf(body).AccountId);
    }

    [UnitFact]
    public void GivenATransactionEvent_WhenRead_ThenAnEventWithoutSubscription()
    {
        var reading = Assert.IsType<WebhookReading.Event>(Read(PaddleEvents.Transaction()));

        Assert.Equal("transaction.completed", reading.Value.EventType);
        Assert.Equal("evt_01txn", reading.Value.EventId);
        Assert.Null(reading.Value.Subscription);
    }

    [UnitTheory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"event_id\":\"e\",\"event_type\":\"subscription.updated\",\"occurred_at\":\"2026-12-05T10:00:00Z\",\"data\":{}}")]
    [InlineData("{\"event_id\":\"e\",\"event_type\":\"subscription.updated\",\"occurred_at\":\"nope\",\"data\":{\"id\":\"s\",\"status\":\"active\"}}")]
    [InlineData("{\"event_id\":\"e\",\"event_type\":\"subscription.updated\",\"occurred_at\":\"2026-12-05T10:00:00Z\",\"data\":{\"id\":\"s\",\"status\":\"unheard_of\"}}")]
    public void GivenMalformedJson_WhenRead_ThenUnreadable(string body)
    {
        Assert.IsType<WebhookReading.Unreadable>(Read(body));
    }

    [UnitFact]
    public void GivenABadSignature_WhenRead_ThenInvalid()
    {
        var body = PaddleEvents.Subscription();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Paddle-Signature"] = PaddleEvents.Sign(body, "another_secret", s_now)
        };

        Assert.IsType<WebhookReading.Invalid>(Read(body, headers));
        Assert.IsType<WebhookReading.Invalid>(Read(body, []));
        Assert.IsType<WebhookReading.Invalid>(Read("not json", headers));
    }
}
