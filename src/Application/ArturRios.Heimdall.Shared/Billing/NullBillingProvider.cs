using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>The provider when billing is off: every call is unavailable and no webhook is authentic.</summary>
public sealed class NullBillingProvider : IBillingProvider
{
    public string Name => "none";

    public Task<BillingResult<Uri>> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct) =>
        Task.FromResult(BillingResult<Uri>.Unavailable());

    public Task<BillingResult<bool>> ChangePlanAsync(
        string subscriptionId, string planCode, BillingCycles cycle, CancellationToken ct) =>
        Task.FromResult(BillingResult<bool>.Unavailable());

    public Task<BillingResult<Uri>> CreatePortalSessionAsync(
        string customerId, string? subscriptionId, CancellationToken ct) =>
        Task.FromResult(BillingResult<Uri>.Unavailable());

    public Task<BillingResult<IReadOnlyList<PlanPrice>>> GetPricesAsync(CancellationToken ct) =>
        Task.FromResult(BillingResult<IReadOnlyList<PlanPrice>>.Unavailable());

    public WebhookReading ReadWebhook(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now) =>
        new WebhookReading.Invalid();
}
