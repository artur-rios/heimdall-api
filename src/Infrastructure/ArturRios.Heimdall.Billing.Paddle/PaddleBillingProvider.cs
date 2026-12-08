using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;

namespace ArturRios.Heimdall.Billing.Paddle;

/// <summary>Paddle behind the neutral port: plan codes and cycles in, price ids on the wire, plan codes back.</summary>
public sealed class PaddleBillingProvider(PaddleClient client, PaddleOptions options) : IBillingProvider
{
    private const string UnknownPlan = "unknown_plan";

    private readonly PaddleWebhookReader _reader = new(options);

    public string Name => PaddleBillingRegistration.ProviderName;

    public Task<BillingResult<CheckoutSession>> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct) =>
        PriceId(request.PlanCode, request.Cycle) is { } priceId
            ? client.CreateCheckoutAsync(priceId, request.AccountId, request.CustomerId, ct)
            : Task.FromResult(BillingResult<CheckoutSession>.Rejected(UnknownPlan));

    public Task<BillingResult<CheckoutStates>> GetCheckoutStateAsync(string checkoutId, CancellationToken ct) =>
        client.GetCheckoutStateAsync(checkoutId, ct);

    public Task<BillingResult<bool>> CancelCheckoutAsync(string checkoutId, CancellationToken ct) =>
        client.CancelCheckoutAsync(checkoutId, ct);

    public Task<BillingResult<bool>> ChangePlanAsync(
        string subscriptionId, string planCode, BillingCycles cycle, CancellationToken ct) =>
        PriceId(planCode, cycle) is { } priceId
            ? client.ChangePlanAsync(subscriptionId, priceId, ct)
            : Task.FromResult(BillingResult<bool>.Rejected(UnknownPlan));

    public Task<BillingResult<bool>> CancelSubscriptionAsync(string subscriptionId, CancellationToken ct) =>
        client.CancelSubscriptionAsync(subscriptionId, ct);

    public Task<BillingResult<SubscriptionCancellationStates>> GetSubscriptionStateAsync(
        string subscriptionId, CancellationToken ct) =>
        client.GetSubscriptionStateAsync(subscriptionId, ct);

    public Task<BillingResult<Uri>> CreatePortalSessionAsync(
        string customerId, string? subscriptionId, CancellationToken ct) =>
        client.CreatePortalSessionAsync(customerId, subscriptionId, ct);

    public async Task<BillingResult<IReadOnlyList<PlanPrice>>> GetPricesAsync(CancellationToken ct)
    {
        var ids = options.PriceIds.Values.SelectMany(price => new[] { price.Monthly, price.Yearly }).ToList();
        var result = await client.GetPricesAsync(ids, ct);

        if (result.Outcome != BillingOutcomes.Ok)
        {
            return result.Outcome == BillingOutcomes.Rejected
                ? BillingResult<IReadOnlyList<PlanPrice>>.Rejected(result.ErrorCode)
                : BillingResult<IReadOnlyList<PlanPrice>>.Unavailable();
        }

        var prices = new List<PlanPrice>();

        foreach (var price in result.Value!)
        {
            if (options.PlanFor(price.PriceId) is { } plan)
            {
                prices.Add(new PlanPrice(plan.PlanCode, plan.Cycle, price.Amount, price.CurrencyCode));
            }
        }

        return BillingResult<IReadOnlyList<PlanPrice>>.Ok(prices);
    }

    public WebhookReading ReadWebhook(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now) =>
        _reader.Read(headers, body, now);

    private string? PriceId(string planCode, BillingCycles cycle) =>
        options.PriceIds.ContainsKey(planCode) ? options.PriceIdFor(planCode, cycle) : null;
}
