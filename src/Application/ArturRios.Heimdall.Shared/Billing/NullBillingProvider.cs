using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>The provider when billing is off: every call is unavailable and no webhook is authentic.</summary>
public sealed class NullBillingProvider : IBillingProvider
{
    public string Name => "none";

    public Task<BillingResult<CheckoutSession>> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct) =>
        Task.FromResult(BillingResult<CheckoutSession>.Unavailable());

    public Task<BillingResult<CheckoutStates>> GetCheckoutStateAsync(string checkoutId, CancellationToken ct) =>
        Task.FromResult(BillingResult<CheckoutStates>.Unavailable());

    public Task<BillingResult<bool>> CancelCheckoutAsync(string checkoutId, CancellationToken ct) =>
        Task.FromResult(BillingResult<bool>.Unavailable());

    public Task<BillingResult<bool>> ChangePlanAsync(
        string subscriptionId, string planCode, BillingCycles cycle, CancellationToken ct) =>
        Task.FromResult(BillingResult<bool>.Unavailable());

    public Task<BillingResult<bool>> CancelSubscriptionAsync(string subscriptionId, CancellationToken ct) =>
        Task.FromResult(BillingResult<bool>.Unavailable());

    public Task<BillingResult<SubscriptionCancellationStates>> GetSubscriptionStateAsync(
        string subscriptionId, CancellationToken ct) =>
        Task.FromResult(BillingResult<SubscriptionCancellationStates>.Unavailable());

    public Task<BillingResult<Uri>> CreatePortalSessionAsync(
        string customerId, string? subscriptionId, CancellationToken ct) =>
        Task.FromResult(BillingResult<Uri>.Unavailable());

    public Task<BillingResult<IReadOnlyList<PlanPrice>>> GetPricesAsync(CancellationToken ct) =>
        Task.FromResult(BillingResult<IReadOnlyList<PlanPrice>>.Unavailable());

    public WebhookReading ReadWebhook(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now) =>
        new WebhookReading.Invalid();
}
