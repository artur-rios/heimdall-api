namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>How a call to the payment provider ended.</summary>
public enum BillingOutcomes
{
    /// <summary>The provider accepted the call.</summary>
    Ok,

    /// <summary>The provider refused the call: what was sent is wrong or not allowed.</summary>
    Rejected,

    /// <summary>The provider could not be reached or failed: the call may be tried again later.</summary>
    Unavailable
}

/// <summary>What a provider call answered: its outcome, the value on success, and the provider's error code on refusal.</summary>
public sealed record BillingResult<T>(BillingOutcomes Outcome, T? Value, string? ErrorCode)
{
    public static BillingResult<T> Ok(T value) => new(BillingOutcomes.Ok, value, null);

    public static BillingResult<T> Rejected(string? errorCode) => new(BillingOutcomes.Rejected, default, errorCode);

    public static BillingResult<T> Unavailable() => new(BillingOutcomes.Unavailable, default, null);
}
