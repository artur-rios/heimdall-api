using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle.Support;

/// <summary>Builds the bodies of Paddle's webhook events, and signs them the way Paddle does.</summary>
public static class PaddleEvents
{
    public const string Secret = "pdl_ntfset_placeholder";
    public const string StarterMonthly = "pri_01m93kr2f9hezakmfxhg8d805s";
    public const string GrowthYearly = "pri_01m93kr3c64ffsbq77j3h2vcyq";

    public static readonly Guid AccountId = Guid.Parse("6f1c3c3e-8a43-4f0e-9d51-0a1f6b1d2c33");

    /// <summary>A subscription event; <paramref name="accountId" /> null leaves the custom data out.</summary>
    public static string Subscription(
        string eventType = "subscription.updated",
        string status = "active",
        string priceId = GrowthYearly,
        string subscriptionId = "sub_01test",
        string customerId = "ctm_01test",
        Guid? accountId = null,
        string eventId = "evt_01test",
        string occurredAt = "2026-12-05T10:00:00.000000Z",
        string periodEndsAt = "2027-12-05T10:00:00Z")
    {
        var data = new Dictionary<string, object?>
        {
            ["id"] = subscriptionId,
            ["status"] = status,
            ["customer_id"] = customerId,
            ["items"] = new[] { new { price = new { id = priceId } } },
            ["current_billing_period"] = new { ends_at = periodEndsAt }
        };

        if (accountId is not null)
        {
            data["custom_data"] = new { customerAccountId = accountId.Value.ToString() };
        }

        return Serialize(eventId, eventType, occurredAt, data);
    }

    /// <summary>An event that is not about a subscription.</summary>
    public static string Transaction(string eventType = "transaction.completed") =>
        Serialize("evt_01txn", eventType, "2026-12-05T10:00:00.000000Z", new Dictionary<string, object?>
        {
            ["id"] = "txn_01test",
            ["status"] = "completed",
            ["customer_id"] = "ctm_01test"
        });

    /// <summary>The Paddle-Signature header for <paramref name="body" />, signed at <paramref name="timestamp" />.</summary>
    public static string Sign(string body, string secret, DateTimeOffset timestamp) =>
        $"ts={timestamp.ToUnixTimeSeconds()};h1={Hash(timestamp.ToUnixTimeSeconds().ToString(), body, secret)}";

    public static string Hash(string timestamp, string body, string secret) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}:{body}")));

    /// <summary>The headers of a webhook request signed with <see cref="Secret" /> at <paramref name="timestamp" />.</summary>
    public static Dictionary<string, string> Headers(string body, DateTimeOffset timestamp) =>
        new(StringComparer.OrdinalIgnoreCase) { ["Paddle-Signature"] = Sign(body, Secret, timestamp) };

    private static string Serialize(string eventId, string eventType, string occurredAt, Dictionary<string, object?> data) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["event_id"] = eventId,
            ["event_type"] = eventType,
            ["occurred_at"] = occurredAt,
            ["data"] = data
        });
}
