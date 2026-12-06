using System.Globalization;
using System.Text.Json;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;

namespace ArturRios.Heimdall.Billing.Paddle;

/// <summary>
///     Authenticates a Paddle webhook request and reads its payload into a neutral event. Every <c>subscription.*</c>
///     event is read through <c>data.status</c>; any other event carries no subscription. The account id in the custom
///     data is read only with its valid proof (<see cref="PaddleAccountProof" />).
/// </summary>
public sealed class PaddleWebhookReader(PaddleOptions options)
{
    private const string SubscriptionEventPrefix = "subscription.";

    public WebhookReading Read(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now)
    {
        var header = headers.FirstOrDefault(pair => string.Equals(pair.Key, PaddleSignature.HeaderName, StringComparison.OrdinalIgnoreCase)).Value;

        if (!PaddleSignature.IsValid(header, body, options.WebhookSecret, now))
        {
            return new WebhookReading.Invalid();
        }

        try
        {
            using var document = JsonDocument.Parse(body);

            return ReadEvent(document.RootElement) is { } providerEvent
                ? new WebhookReading.Event(providerEvent)
                : new WebhookReading.Unreadable();
        }
        catch (JsonException)
        {
            return new WebhookReading.Unreadable();
        }
    }

    private BillingProviderEvent? ReadEvent(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || Text(root, "event_id") is not { Length: > 0 } eventId
            || Text(root, "event_type") is not { Length: > 0 } eventType
            || !DateTimeOffset.TryParse(Text(root, "occurred_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var occurredAt))
        {
            return null;
        }

        var occurred = occurredAt.UtcDateTime;

        if (!eventType.StartsWith(SubscriptionEventPrefix, StringComparison.Ordinal))
        {
            return new BillingProviderEvent(eventId, eventType, occurred, null);
        }

        return root.TryGetProperty("data", out var data) && ReadSubscription(data) is { } subscription
            ? new BillingProviderEvent(eventId, eventType, occurred, subscription)
            : null;
    }

    private ProviderSubscription? ReadSubscription(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object
            || Text(data, "id") is not { Length: > 0 } id
            || StateOf(Text(data, "status")) is not { } state)
        {
            return null;
        }

        string? planCode = null;
        BillingCycles? cycle = null;

        if (data.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Array
            && items.GetArrayLength() > 0
            && items[0].ValueKind == JsonValueKind.Object
            && items[0].TryGetProperty("price", out var price)
            && Text(price, "id") is { } priceId
            && options.PlanFor(priceId) is { } plan)
        {
            planCode = plan.PlanCode;
            cycle = plan.Cycle;
        }

        DateTime? periodEndsAt = null;

        if (data.TryGetProperty("current_billing_period", out var period)
            && Text(period, "ends_at") is { } endsAt
            && DateTimeOffset.TryParse(endsAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ends))
        {
            periodEndsAt = ends.UtcDateTime;
        }

        Guid? accountId = null;

        // Anyone can open a checkout of their own naming any account id; only one Heimdall opened carries its proof.
        // Without it the event names no account, so it is resolved by its subscription id alone.
        if (data.TryGetProperty("custom_data", out var custom)
            && Text(custom, "customerAccountId") is { } account
            && Guid.TryParse(account, out var parsed)
            && PaddleAccountProof.Verifies(parsed, Text(custom, PaddleAccountProof.Field), options.WebhookSecret))
        {
            accountId = parsed;
        }

        return new ProviderSubscription(id, Text(data, "customer_id"), state, planCode, cycle, periodEndsAt, accountId);
    }

    private static SubscriptionStates? StateOf(string? status) => status switch
    {
        "active" or "trialing" => SubscriptionStates.Active,
        "past_due" => SubscriptionStates.PastDue,
        "canceled" or "paused" => SubscriptionStates.Ended,
        _ => null
    };

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
