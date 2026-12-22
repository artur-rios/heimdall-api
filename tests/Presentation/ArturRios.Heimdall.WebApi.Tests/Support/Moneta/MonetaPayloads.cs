using System.Text.Json;
using ArturRios.Billing;

namespace ArturRios.Heimdall.WebApi.Tests.Support.Moneta;

/// <summary>
///     Moneta's webhook bodies for Heimdall's tests: a <c>subscription.*</c> event whose subscription's metadata
///     carries the account's reference and its proof, as the package puts them on the checkout. Ported from
///     dotnet-billing-moneta's tests/Support/MonetaPayloads.cs.
/// </summary>
public static class MonetaPayloads
{
    /// <summary>A webhook secret for tests: <c>whsec_</c> and base64.</summary>
    public const string Secret = "whsec_dGVzdC1zZWNyZXQtZm9yLWhlaW1kYWxs";

    /// <summary>The price ids the tests register, every plan in both cycles.</summary>
    public const string PriceIds =
        "starter:price_starter_m:price_starter_y,growth:price_growth_m:price_growth_y,scale:price_scale_m:price_scale_y";

    /// <summary>
    ///     A <c>subscription.*</c> event. <paramref name="reference" /> is signed with <paramref name="proofSecret" />
    ///     (the test secret by default); a null reference sends no metadata.
    /// </summary>
    public static string Subscription(
        string type, string state, string id, string priceId, string? reference, DateTimeOffset createdAt,
        string eventId, DateTimeOffset? periodEnd = null, string customerId = "cus_heimdall",
        string? proofSecret = null, bool cancelAtPeriodEnd = false) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = eventId,
            ["type"] = type,
            ["createdAt"] = createdAt.ToString("O"),
            ["data"] = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["customerId"] = customerId,
                ["priceId"] = priceId,
                ["quantity"] = 1,
                ["couponCode"] = null,
                ["currency"] = "BRL",
                ["state"] = state,
                ["givesAccess"] = state is "Active" or "Trialing" or "PastDue",
                ["currentPeriodStart"] = createdAt.ToString("O"),
                ["currentPeriodEnd"] = (periodEnd ?? createdAt.AddMonths(1)).ToString("O"),
                ["trialEnd"] = null,
                ["cancelAtPeriodEnd"] = cancelAtPeriodEnd,
                ["canceledAt"] = null,
                ["suspendedAt"] = null,
                ["scheduledPriceId"] = null,
                ["scheduledQuantity"] = null,
                ["metadata"] = reference is null
                    ? new Dictionary<string, string>()
                    : ReferenceProof.Fields(reference, proofSecret ?? Secret)
            }
        });
}
