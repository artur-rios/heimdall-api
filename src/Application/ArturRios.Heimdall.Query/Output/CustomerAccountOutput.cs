using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>
///     A customer account as its holder and the System Admins see it (UC-75, UC-81): who holds it, its effective
///     status, its plan and limits, and what it uses of them.
/// </summary>
public class CustomerAccountOutput : QueryOutput
{
    public Guid Id { get; init; }

    /// <summary>The holder's public id; <c>null</c> once the holder is gone.</summary>
    public Guid? PersonId { get; init; }

    public string? Name { get; init; }

    public string? Email { get; init; }

    /// <summary>The effective status, camelCase: <c>noPlan</c>, <c>active</c>, <c>pastDue</c> or <c>suspended</c>.</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>The plan's code; <c>null</c> without a plan.</summary>
    public string? Plan { get; init; }

    public string? PlanName { get; init; }

    public int? MaxScopes { get; init; }

    public int? MaxUsers { get; init; }

    /// <summary>The live scopes billed to the account.</summary>
    public int Scopes { get; init; }

    /// <summary>The live users of those scopes, counted as the plan's limit counts them (FR-BI-01).</summary>
    public int Users { get; init; }

    public bool Complimentary { get; init; }

    public DateTime? ComplimentaryUntil { get; init; }

    /// <summary>The subscription's billing cycle, <c>monthly</c> or <c>yearly</c>; <c>null</c> without one.</summary>
    public string? BillingCycle { get; init; }

    /// <summary>When the period paid for ends (UTC); <c>null</c> without a subscription.</summary>
    public DateTime? CurrentPeriodEndsAt { get; init; }

    /// <summary>
    ///     Whether the subscription ends, rather than renews, at <see cref="CurrentPeriodEndsAt" />: the customer
    ///     canceled it at the provider.
    /// </summary>
    public bool CancelsAtPeriodEnd { get; init; }

    /// <summary>When the grace after a failed payment ends (UTC); <c>null</c> when none runs.</summary>
    public DateTime? GraceEndsAt { get; init; }

    /// <summary>Whether the account has a subscription with the payment provider.</summary>
    public bool Subscribed { get; init; }

    /// <summary>When the account was suspended for the lapse (UTC); <c>null</c> unless it is suspended.</summary>
    public DateTime? SuspendedAt { get; init; }

    /// <summary>When the suspended account and its scopes are deleted (UTC); <c>null</c> unless it is suspended.</summary>
    public DateTime? DeletionDueAt { get; init; }

    /// <summary>
    ///     Why the account lapsed, camelCase: <c>paymentFailed</c>, <c>subscriptionEnded</c> or <c>grantEnded</c>; the
    ///     stored value, <c>null</c> when none was recorded.
    /// </summary>
    public string? LapseCause { get; init; }

    /// <summary>
    ///     Whether the account has a checkout at the payment provider whose subscription has not reached it yet
    ///     (UC-76): its holder's next checkout asks the provider where it stands first. A System Admin may forget it
    ///     (UC-84). <c>false</c> while billing is off.
    /// </summary>
    public bool PendingCheckout { get; init; }

    /// <summary>When the pending checkout was started (UTC); <c>null</c> without one, or when it is not known.</summary>
    public DateTime? PendingCheckoutAt { get; init; }

    public DateTime CreatedAt { get; init; }
}
