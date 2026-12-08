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

    /// <summary>Starts a checkout and returns its id and the address to send the customer to.</summary>
    Task<BillingResult<CheckoutSession>> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct);

    /// <summary>Reads where a checkout this provider opened stands.</summary>
    Task<BillingResult<CheckoutStates>> GetCheckoutStateAsync(string checkoutId, CancellationToken ct);

    /// <summary>Cancels an open checkout, so it can no longer be paid.</summary>
    Task<BillingResult<bool>> CancelCheckoutAsync(string checkoutId, CancellationToken ct);

    /// <summary>Moves a subscription to another plan and cycle.</summary>
    Task<BillingResult<bool>> ChangePlanAsync(
        string subscriptionId, string planCode, BillingCycles cycle, CancellationToken ct);

    /// <summary>Cancels a subscription at once, so the provider takes no further payment.</summary>
    Task<BillingResult<bool>> CancelSubscriptionAsync(string subscriptionId, CancellationToken ct);

    /// <summary>
    ///     Reads whether the provider has canceled a subscription. Only the provider's word that it is canceled answers
    ///     <c>Canceled</c>; a subscription it can't read, or a status the provider doesn't document, is
    ///     <c>Unavailable</c>. The billing pass asks when a cancel is refused, since an earlier run may have canceled it
    ///     already.
    /// </summary>
    Task<BillingResult<SubscriptionCancellationStates>> GetSubscriptionStateAsync(
        string subscriptionId, CancellationToken ct);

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
