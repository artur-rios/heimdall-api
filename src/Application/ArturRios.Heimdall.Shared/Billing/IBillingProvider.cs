using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>
///     The payment provider, as billing sees it: plan codes, cycles, subscription ids and neutral events. A provider
///     lives in its own project and is chosen by <c>HEIMDALL_BILLING_PROVIDER</c>.
/// </summary>
public interface IBillingProvider
{
    /// <summary>The provider's name, which is also the webhook route's <c>{provider}</c> segment.</summary>
    string Name { get; }

    /// <summary>Starts a checkout and returns the address to send the customer to.</summary>
    Task<BillingResult<Uri>> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct);

    /// <summary>Moves a subscription to another plan and cycle.</summary>
    Task<BillingResult<bool>> ChangePlanAsync(
        string subscriptionId, string planCode, BillingCycles cycle, CancellationToken ct);

    /// <summary>Opens the provider's portal for a customer and returns its address.</summary>
    Task<BillingResult<Uri>> CreatePortalSessionAsync(string customerId, string? subscriptionId, CancellationToken ct);

    /// <summary>Reads the price of every plan and cycle.</summary>
    Task<BillingResult<IReadOnlyList<PlanPrice>>> GetPricesAsync(CancellationToken ct);

    /// <summary>
    ///     Authenticates a webhook request and reads its event. <paramref name="headers" /> are keyed
    ///     case-insensitively.
    /// </summary>
    WebhookReading ReadWebhook(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now);
}
