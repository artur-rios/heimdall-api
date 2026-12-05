using System.Linq.Expressions;
using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Domain.Billing;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     A paying customer's account (FR-BI-02): one <c>ScopeAdmin</c>, its holder, on a plan that limits the
///     scopes billed to it and the users in them. A holderless account — its holder was deleted while a scope it
///     pays for kept another owner (FR-BI-07) — holds no personal data and is never in force.
/// </summary>
public class CustomerAccount : Entity<long>
{
    public Guid PublicId { get; init; } = Guid.NewGuid();

    /// <summary>The holder (internal Id); <c>null</c> once they are gone.</summary>
    public long? PersonId { get; set; }

    public Person? Person { get; init; }

    public long? PlanId { get; set; }

    public Plan? Plan { get; set; }

    public CustomerAccountStatuses Status { get; set; }

    /// <summary>Whether the plan is a free grant (FR-BI-09).</summary>
    public bool IsComplimentary { get; set; }

    /// <summary>When the free grant ends; <c>null</c> for none.</summary>
    public DateTime? ComplimentaryUntil { get; set; }

    /// <summary>The payment provider's id for the paying customer; <c>null</c> before any payment.</summary>
    public string? BillingCustomerId { get; set; }

    /// <summary>The provider's id for the live subscription; <c>null</c> for none. Unique where set.</summary>
    public string? BillingSubscriptionId { get; set; }

    public BillingCycles? BillingCycle { get; set; }

    /// <summary>When the period paid for ends (UTC).</summary>
    public DateTime? CurrentPeriodEndsAt { get; set; }

    /// <summary>When the grace after a failed payment ends (UTC); <c>null</c> when not running.</summary>
    public DateTime? GraceEndsAt { get; set; }

    /// <summary>The time of the newest provider event applied (UTC).</summary>
    public DateTime? LastBillingEventAt { get; set; }

    public DateTime CreatedAt { get; init; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>
    ///     Frozen (FR-BI-07): its holder is gone, logically deleted, or suspended for their erasure (a request NFR-12
    ///     blocks suspends nothing). Their deletion left it without a plan, and the scopes it pays for that others
    ///     still own wait for a System Admin to move them (UC-82); a grant would bring it back for a person who is
    ///     gone (AF-80c).
    /// </summary>
    public static Expression<Func<CustomerAccount, bool>> Frozen { get; } = account =>
        account.PersonId == null || account.Person!.IsDeleted ||
        (account.Person.ErasureRequestedAt != null && account.Person.ErasureBlockedReason == null);

    /// <summary>
    ///     In force at <paramref name="now" /> (FR-BI-02): <c>Active</c>, on a plan, with a holder, and not on a free
    ///     grant that has ended.
    /// </summary>
    public bool IsActiveAt(DateTime now) =>
        Status == CustomerAccountStatuses.Active && PlanId is not null && PersonId is not null &&
        (!IsComplimentary || ComplimentaryUntil is null || ComplimentaryUntil > now);

    /// <summary>
    ///     The status shown at <paramref name="now" />: an <c>Active</c> account that is not in force reads as
    ///     <c>NoPlan</c>.
    /// </summary>
    public CustomerAccountStatuses EffectiveStatusAt(DateTime now) =>
        Status == CustomerAccountStatuses.Active && !IsActiveAt(now) ? CustomerAccountStatuses.NoPlan : Status;

    /// <summary>
    ///     Moves the account to what the provider says about its subscription, and returns the status it had.
    ///     <c>Active</c> puts the account on the plan and ends a free grant; <c>PastDue</c> starts the grace
    ///     period unless one runs; <c>Ended</c> forgets the subscription and, unless a free grant is in force,
    ///     puts an <c>Active</c> account in grace. It leaves <see cref="LastBillingEventAt" /> to the caller.
    /// </summary>
    public CustomerAccountStatuses ApplySubscription(SubscriptionSnapshot snapshot, DateTime now, TimeSpan grace)
    {
        var previous = Status;

        switch (snapshot.State)
        {
            case SubscriptionStates.Active:
                Status = CustomerAccountStatuses.Active;
                PlanId = snapshot.PlanId;
                BillingCycle = snapshot.Cycle;
                CurrentPeriodEndsAt = snapshot.PeriodEndsAt;
                BillingSubscriptionId = snapshot.SubscriptionId;
                BillingCustomerId = snapshot.CustomerId ?? BillingCustomerId;
                GraceEndsAt = null;
                IsComplimentary = false;
                ComplimentaryUntil = null;
                break;

            case SubscriptionStates.PastDue:
                BillingSubscriptionId = snapshot.SubscriptionId;
                BillingCustomerId = snapshot.CustomerId ?? BillingCustomerId;

                if (Status is CustomerAccountStatuses.Active or CustomerAccountStatuses.PastDue)
                {
                    Status = CustomerAccountStatuses.PastDue;
                    GraceEndsAt ??= now + grace;
                }

                break;

            case SubscriptionStates.Ended:
                BillingSubscriptionId = null;
                BillingCycle = null;

                if (Status == CustomerAccountStatuses.Active && !(IsComplimentary && IsActiveAt(now)))
                {
                    Status = CustomerAccountStatuses.PastDue;
                    GraceEndsAt ??= now + grace;
                }

                break;
        }

        return previous;
    }
}
