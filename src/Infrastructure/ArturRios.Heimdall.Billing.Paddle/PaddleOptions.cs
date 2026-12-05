using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Billing.Paddle;

/// <summary>Which Paddle account the API talks to.</summary>
public enum PaddleEnvironments
{
    /// <summary>Paddle's sandbox, with its own keys and prices.</summary>
    Sandbox,

    /// <summary>Paddle's live account.</summary>
    Production
}

/// <summary>
///     Paddle's settings: the account, the credentials, the checkout page and the price of every plan and cycle. All of
///     them are required once Paddle is the provider, and a wrong one stops the host at start-up.
/// </summary>
public sealed class PaddleOptions
{
    public const string EnvironmentVariable = "HEIMDALL_PADDLE_ENVIRONMENT";
    public const string ApiKeyVariable = "HEIMDALL_PADDLE_API_KEY";
    public const string WebhookSecretVariable = "HEIMDALL_PADDLE_WEBHOOK_SECRET";
    public const string PriceIdsVariable = "HEIMDALL_PADDLE_PRICE_IDS";
    public const string CheckoutUrlVariable = "HEIMDALL_PADDLE_CHECKOUT_URL";

    private const string SandboxKeyPrefix = "pdl_sdbx_";
    private const string LiveKeyPrefix = "pdl_live_";

    private readonly IReadOnlyDictionary<string, (string Monthly, string Yearly)> _priceIds =
        new Dictionary<string, (string Monthly, string Yearly)>();

    private readonly Dictionary<string, (string PlanCode, BillingCycles Cycle)> _plansByPriceId = [];

    public PaddleEnvironments Environment { get; init; }

    public string ApiKey { get; init; } = string.Empty;

    public string WebhookSecret { get; init; } = string.Empty;

    /// <summary>The page Paddle's checkout opens on, sent as each transaction's checkout address.</summary>
    public string CheckoutUrl { get; init; } = string.Empty;

    /// <summary>
    ///     Each plan code's monthly and yearly price ids. Setting them builds the reverse map at once, and throws when
    ///     one price id is given twice, since an event naming it could not be told apart.
    /// </summary>
    public IReadOnlyDictionary<string, (string Monthly, string Yearly)> PriceIds
    {
        get => _priceIds;
        init
        {
            _priceIds = value;
            _plansByPriceId = PlansByPriceId(value);
        }
    }

    /// <summary>The price id of a plan and cycle. Throws for a plan code that has none.</summary>
    public string PriceIdFor(string planCode, BillingCycles cycle) =>
        PriceIds.TryGetValue(planCode, out var ids)
            ? cycle == BillingCycles.Yearly ? ids.Yearly : ids.Monthly
            : throw new KeyNotFoundException($"No price is set for the plan '{planCode}'.");

    /// <summary>The plan and cycle a price id belongs to, or null when it is none of the configured ones.</summary>
    public (string PlanCode, BillingCycles Cycle)? PlanFor(string priceId) =>
        _plansByPriceId.TryGetValue(priceId, out var plan) ? plan : null;

    /// <summary>
    ///     Reads the settings. Throws, naming the variables and never their values, when any is missing, when the
    ///     price ids do not cover every seeded plan code exactly once or repeat a price id, when the key's prefix contradicts the
    ///     environment, or when the checkout address is http outside localhost.
    /// </summary>
    public static PaddleOptions From(Func<string, string?> read)
    {
        string[] names = [EnvironmentVariable, ApiKeyVariable, WebhookSecretVariable, PriceIdsVariable, CheckoutUrlVariable];
        var missing = names.Where(name => string.IsNullOrWhiteSpace(read(name))).ToList();

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Paddle is the billing provider, but these settings are missing: {string.Join(", ", missing)}.");
        }

        var environment = read(EnvironmentVariable)!.Trim().ToLowerInvariant() switch
        {
            "sandbox" => PaddleEnvironments.Sandbox,
            "production" => PaddleEnvironments.Production,
            _ => throw new InvalidOperationException($"{EnvironmentVariable} must be sandbox or production.")
        };

        var apiKey = read(ApiKeyVariable)!.Trim();

        if (environment == PaddleEnvironments.Production && apiKey.StartsWith(SandboxKeyPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{ApiKeyVariable} is a sandbox key, but {EnvironmentVariable} is production.");
        }

        if (environment == PaddleEnvironments.Sandbox && apiKey.StartsWith(LiveKeyPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{ApiKeyVariable} is a live key, but {EnvironmentVariable} is sandbox.");
        }

        var checkoutUrl = read(CheckoutUrlVariable)!.Trim();

        if (!Uri.TryCreate(checkoutUrl, UriKind.Absolute, out var checkout)
            || !(checkout.Scheme == Uri.UriSchemeHttps
                 || (checkout.Scheme == Uri.UriSchemeHttp && (checkout.IsLoopback || checkout.Host == "localhost"))))
        {
            throw new InvalidOperationException(
                $"{CheckoutUrlVariable} must be an https address, or http on localhost.");
        }

        return new PaddleOptions
        {
            Environment = environment,
            ApiKey = apiKey,
            WebhookSecret = read(WebhookSecretVariable)!.Trim(),
            CheckoutUrl = checkoutUrl,
            PriceIds = ParsePriceIds(read(PriceIdsVariable)!)
        };
    }

    private static Dictionary<string, (string PlanCode, BillingCycles Cycle)> PlansByPriceId(
        IReadOnlyDictionary<string, (string Monthly, string Yearly)> priceIds)
    {
        var plans = new Dictionary<string, (string PlanCode, BillingCycles Cycle)>(StringComparer.Ordinal);

        foreach (var (code, ids) in priceIds)
        {
            foreach (var (id, cycle) in new[] { (ids.Monthly, BillingCycles.Monthly), (ids.Yearly, BillingCycles.Yearly) })
            {
                // A price id is not a secret, so naming it helps the operator find the typo.
                if (!plans.TryAdd(id, (code, cycle)))
                {
                    throw new InvalidOperationException($"{PriceIdsVariable} gives the price id '{id}' more than once.");
                }
            }
        }

        return plans;
    }

    private static Dictionary<string, (string Monthly, string Yearly)> ParsePriceIds(string value)
    {
        var prices = new Dictionary<string, (string Monthly, string Yearly)>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split(':', StringSplitOptions.TrimEntries);

            if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty))
            {
                throw new InvalidOperationException(
                    $"{PriceIdsVariable} takes code:monthlyPriceId:yearlyPriceId entries, comma-separated.");
            }

            if (!Plan.SeededIds.ContainsKey(parts[0]))
            {
                throw new InvalidOperationException($"{PriceIdsVariable} names the unknown plan code '{parts[0]}'.");
            }

            if (!prices.TryAdd(parts[0], (parts[1], parts[2])))
            {
                throw new InvalidOperationException($"{PriceIdsVariable} names the plan code '{parts[0]}' twice.");
            }
        }

        var absent = Plan.SeededIds.Keys.Where(code => !prices.ContainsKey(code)).ToList();

        if (absent.Count > 0)
        {
            throw new InvalidOperationException(
                $"{PriceIdsVariable} lacks the plan codes: {string.Join(", ", absent)}.");
        }

        return prices.ToDictionary(pair => pair.Key.ToLowerInvariant(), pair => pair.Value);
    }
}
