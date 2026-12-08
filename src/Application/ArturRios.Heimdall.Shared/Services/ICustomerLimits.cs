namespace ArturRios.Heimdall.Shared.Services;

/// <summary>Why a customer limit refuses a new user or scope (FR-BI-05, FR-BI-06).</summary>
public enum LimitRefusal
{
    None,
    NotActive,
    PaymentOverdue,
    Suspended,
    UserLimitReached,
    ScopeLimitReached
}

/// <summary>What a customer account uses (FR-BI-01): live billed scopes, and the users in them pooled.</summary>
public sealed record CustomerUsage(int Scopes, int Users);

/// <summary>
///     The one check every path asks before it adds a user to a scope or a scope to a customer account (FR-BI-05,
///     FR-BI-06). Unbilled scopes are never limited.
/// </summary>
public interface ICustomerLimits
{
    /// <summary>Whether a new user may join the scope: <c>None</c> for an unbilled scope.</summary>
    Task<LimitRefusal> CheckNewUserAsync(long scopeId, CancellationToken cancellationToken = default);

    /// <summary>Whether the account may own one more live scope.</summary>
    Task<LimitRefusal> CheckNewScopeAsync(long customerAccountId, CancellationToken cancellationToken = default);

    /// <summary>The account's live billed scopes and the users in them.</summary>
    Task<CustomerUsage> UsageAsync(long customerAccountId, CancellationToken cancellationToken = default);
}
