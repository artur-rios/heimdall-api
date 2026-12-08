using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ArturRios.Heimdall.Shared.Billing;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Billing.Paddle;

/// <summary>A price as Paddle reports it: the amount in minor units of the currency.</summary>
public sealed record PaddlePrice(string PriceId, long Amount, string CurrencyCode);

/// <summary>
///     Paddle's REST API: the calls billing makes. A 2xx is <c>Ok</c>, a 4xx <c>Rejected</c> with Paddle's error
///     code, and a 5xx, a timeout or a network failure <c>Unavailable</c>. The key, the secrets and the bodies are never
///     logged: only the status, the error code and the request path, templated without ids, are.
/// </summary>
public sealed class PaddleClient(HttpClient http, PaddleOptions options, ILogger<PaddleClient> logger)
{
    /// <summary>How long a call may take.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private const int PriceCount = 50;

    private const string TransactionPath = "transactions/{id}";

    private const string SubscriptionPath = "subscriptions/{id}";

    /// <summary>The address the calls go to.</summary>
    public Uri? BaseAddress => http.BaseAddress;

    /// <summary>
    ///     Opens a transaction for a price, carrying the account's id and its proof (<see cref="PaddleAccountProof" />),
    ///     and returns its id and checkout address.
    /// </summary>
    public Task<BillingResult<CheckoutSession>> CreateCheckoutAsync(
        string priceId, Guid accountId, string? customerId, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["items"] = new[] { Item(priceId) },
            ["custom_data"] = new Dictionary<string, string>
            {
                ["customerAccountId"] = accountId.ToString(),
                [PaddleAccountProof.Field] = PaddleAccountProof.For(accountId, options.WebhookSecret)
            },
            ["checkout"] = new Dictionary<string, string> { ["url"] = options.CheckoutUrl }
        };

        if (customerId is not null)
        {
            body["customer_id"] = customerId;
        }

        return SendAsync(HttpMethod.Post, "transactions", "transactions", body, ReadSession, ct);
    }

    /// <summary>
    ///     Reads where a transaction stands. An unknown status is <c>Unavailable</c>: read as closed, it could let a
    ///     paid checkout be paid twice.
    /// </summary>
    public async Task<BillingResult<CheckoutStates>> GetCheckoutStateAsync(string transactionId, CancellationToken ct)
    {
        var result = await SendAsync(
            HttpMethod.Get,
            $"transactions/{Uri.EscapeDataString(transactionId)}",
            TransactionPath,
            null,
            root => Text(root, "data", "status"),
            ct);

        if (result.Outcome != BillingOutcomes.Ok)
        {
            return result.Outcome == BillingOutcomes.Rejected
                ? BillingResult<CheckoutStates>.Rejected(result.ErrorCode)
                : BillingResult<CheckoutStates>.Unavailable();
        }

        CheckoutStates? state = result.Value switch
        {
            "draft" or "ready" => CheckoutStates.Open,
            "billed" or "paid" or "completed" or "past_due" => CheckoutStates.Paid,
            "canceled" => CheckoutStates.Closed,
            _ => null
        };

        if (state is { } known)
        {
            return BillingResult<CheckoutStates>.Ok(known);
        }

        // A status is Paddle's word, not the customer's: it is safe to log.
        logger.LogWarning("Paddle answered /{Path} with a status Heimdall does not know: {Status}", TransactionPath, result.Value);

        return BillingResult<CheckoutStates>.Unavailable();
    }

    /// <summary>Cancels a transaction, which Paddle allows only while it is not paid.</summary>
    public Task<BillingResult<bool>> CancelCheckoutAsync(string transactionId, CancellationToken ct) =>
        SendAsync(
            HttpMethod.Patch,
            $"transactions/{Uri.EscapeDataString(transactionId)}",
            TransactionPath,
            new Dictionary<string, object?> { ["status"] = "canceled" },
            _ => true,
            ct);

    /// <summary>Moves a subscription to another price, prorated immediately.</summary>
    public Task<BillingResult<bool>> ChangePlanAsync(string subscriptionId, string priceId, CancellationToken ct) =>
        SendAsync(
            HttpMethod.Patch,
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}",
            "subscriptions/{id}",
            new Dictionary<string, object?>
            {
                ["items"] = new[] { Item(priceId) },
                ["proration_billing_mode"] = "prorated_immediately"
            },
            _ => true,
            ct);

    /// <summary>
    ///     Cancels a subscription at once. Paddle documents no error code that is specific to canceling a canceled
    ///     subscription, so every 4xx is <c>Rejected</c>.
    /// </summary>
    public Task<BillingResult<bool>> CancelSubscriptionAsync(string subscriptionId, CancellationToken ct) =>
        SendAsync(
            HttpMethod.Post,
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}/cancel",
            "subscriptions/{id}/cancel",
            new Dictionary<string, object?> { ["effective_from"] = "immediately" },
            _ => true,
            ct);

    /// <summary>
    ///     Reads whether Paddle has canceled a subscription. Only <c>canceled</c> is <c>Canceled</c>; every other status
    ///     Paddle documents may still charge, so it is <c>NotCanceled</c>. Any failure, a 4xx included, and an unknown
    ///     status are <c>Unavailable</c>: read as canceled, they could suspend an account whose subscription still
    ///     charges.
    /// </summary>
    public async Task<BillingResult<SubscriptionCancellationStates>> GetSubscriptionStateAsync(
        string subscriptionId, CancellationToken ct)
    {
        var result = await SendAsync(
            HttpMethod.Get,
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}",
            SubscriptionPath,
            null,
            root => Text(root, "data", "status"),
            ct);

        if (result.Outcome != BillingOutcomes.Ok)
        {
            return BillingResult<SubscriptionCancellationStates>.Unavailable();
        }

        SubscriptionCancellationStates? state = result.Value switch
        {
            "canceled" => SubscriptionCancellationStates.Canceled,
            "active" or "trialing" or "past_due" or "paused" => SubscriptionCancellationStates.NotCanceled,
            _ => null
        };

        if (state is { } known)
        {
            return BillingResult<SubscriptionCancellationStates>.Ok(known);
        }

        // A status is Paddle's word, not the customer's: it is safe to log.
        logger.LogWarning("Paddle answered /{Path} with a status Heimdall does not know: {Status}", SubscriptionPath, result.Value);

        return BillingResult<SubscriptionCancellationStates>.Unavailable();
    }

    /// <summary>Opens a portal session for a customer and returns its overview address.</summary>
    public Task<BillingResult<Uri>> CreatePortalSessionAsync(
        string customerId, string? subscriptionId, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>();

        if (subscriptionId is not null)
        {
            body["subscription_ids"] = new[] { subscriptionId };
        }

        return SendAsync(
            HttpMethod.Post,
            $"customers/{Uri.EscapeDataString(customerId)}/portal-sessions",
            "customers/{id}/portal-sessions",
            body,
            root => Url(root, "data", "urls", "general", "overview"),
            ct);
    }

    /// <summary>Reads the given prices.</summary>
    public Task<BillingResult<IReadOnlyList<PaddlePrice>>> GetPricesAsync(
        IReadOnlyCollection<string> priceIds, CancellationToken ct) =>
        SendAsync(
            HttpMethod.Get,
            $"prices?id={string.Join(',', priceIds.Select(Uri.EscapeDataString))}&per_page={PriceCount}",
            "prices",
            null,
            ReadPrices,
            ct);

    private static Dictionary<string, object> Item(string priceId) =>
        new() { ["price_id"] = priceId, ["quantity"] = 1 };

    private static CheckoutSession? ReadSession(JsonElement root) =>
        Text(root, "data", "id") is { Length: > 0 } id && Url(root, "data", "checkout", "url") is { } url
            ? new CheckoutSession(id, url)
            : null;

    private static string? Text(JsonElement root, params string[] path)
    {
        var element = root;

        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            {
                return null;
            }
        }

        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    private static Uri? Url(JsonElement root, params string[] path)
    {
        var element = root;

        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            {
                return null;
            }
        }

        return element.ValueKind == JsonValueKind.String
               && Uri.TryCreate(element.GetString(), UriKind.Absolute, out var url)
            ? url
            : null;
    }

    private static IReadOnlyList<PaddlePrice>? ReadPrices(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var prices = new List<PaddlePrice>();

        foreach (var entry in data.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String
                || !entry.TryGetProperty("unit_price", out var unit)
                || unit.ValueKind != JsonValueKind.Object
                || !unit.TryGetProperty("amount", out var amount)
                || amount.ValueKind != JsonValueKind.String
                || !long.TryParse(amount.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
                || !unit.TryGetProperty("currency_code", out var currency)
                || currency.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            prices.Add(new PaddlePrice(id.GetString()!, minor, currency.GetString()!));
        }

        return prices;
    }

    /// <summary>
    ///     Sends one call. <paramref name="requestPath" /> is the path as logged: a template, since a customer's or a
    ///     subscription's id identifies a paying person and stays out of the logs.
    /// </summary>
    private async Task<BillingResult<T>> SendAsync<T>(
        HttpMethod method, string path, string requestPath, object? body, Func<JsonElement, T?> read, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await http.SendAsync(request, ct);
            var status = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                return await ReadAsync(response, read, requestPath, status, ct);
            }

            if (status is >= 400 and < 500)
            {
                var code = await ErrorCodeAsync(response, ct);
                logger.LogWarning("Paddle refused {Method} /{Path} with {Status} {ErrorCode}", method, requestPath, status, code);

                return BillingResult<T>.Rejected(code);
            }

            logger.LogWarning("Paddle failed {Method} /{Path} with {Status}", method, requestPath, status);

            return BillingResult<T>.Unavailable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Paddle timed out on {Method} /{Path}", method, requestPath);

            return BillingResult<T>.Unavailable();
        }
        catch (HttpRequestException exception)
        {
            // Only the type: the message could carry the address or more.
            logger.LogWarning("Paddle was unreachable on {Method} /{Path}: {Failure}", method, requestPath, exception.GetType().Name);

            return BillingResult<T>.Unavailable();
        }
    }

    private async Task<BillingResult<T>> ReadAsync<T>(
        HttpResponseMessage response, Func<JsonElement, T?> read, string path, int status, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            using var document = JsonDocument.Parse(text);

            if (read(document.RootElement) is { } value)
            {
                return BillingResult<T>.Ok(value);
            }
        }
        catch (JsonException)
        {
            // Falls through to the log below.
        }

        logger.LogWarning("Paddle answered /{Path} with {Status}, but not what was asked", path, status);

        return BillingResult<T>.Unavailable();
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));

            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("error", out var error)
                   && error.ValueKind == JsonValueKind.Object
                   && error.TryGetProperty("code", out var code)
                   && code.ValueKind == JsonValueKind.String
                ? code.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
