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

    /// <summary>
    ///     The name of the payment provider that gave <see cref="BillingCustomerId" /> and
    ///     <see cref="BillingSubscriptionId" />. After the provider is replaced, ids another provider gave mean nothing
    ///     to the configured one, so they are read through <see cref="BillingCustomerIdAt" /> and
    ///     <see cref="BillingSubscriptionIdAt" />.
    /// </summary>
    public string? BillingProvider { get; set; }

    /// <summary>
    ///     The provider's id for the last checkout started (UC-76), until a subscription event is applied; <c>null</c>
    ///     for none. A new checkout asks the provider where it stands, so a paid one is not paid twice and an open one
    ///     is canceled (AF-76j).
    /// </summary>
    public string? PendingCheckoutId { get; set; }

    /// <summary>The name of the payment provider that gave <see cref="PendingCheckoutId" />.</summary>
    public string? PendingCheckoutProvider { get; set; }

    /// <summary>
    ///     When <see cref="PendingCheckoutId" /> was started (UTC). The deletion waits while a checkout this recent may
    ///     still be paid, its event not yet arrived.
    /// </summary>
    public DateTime? PendingCheckoutAt { get; set; }

    /// <summary>
    ///     Whether the subscription is set to cancel when its period ends, as the provider last said: the customer
    ///     canceled it, and it still gives access until <see cref="CurrentPeriodEndsAt" />.
    /// </summary>
    public bool CancelsAtPeriodEnd { get; set; }

    public BillingCycles? BillingCycle { get; set; }

    /// <summary>When the period paid for ends (UTC).</summary>
    public DateTime? CurrentPeriodEndsAt { get; set; }

    /// <summary>When the grace after a failed payment ends (UTC); <c>null</c> when not running.</summary>
    public DateTime? GraceEndsAt { get; set; }

    /// <summary>When the account was suspended (UTC); <c>null</c> when it is not.</summary>
    public DateTime? SuspendedAt { get; set; }

    /// <summary>When the scopes the account pays for are deleted if it is still suspended (UTC); <c>null</c> for none.</summary>
    public DateTime? DeletionDueAt { get; set; }

    /// <summary>Why the grace started; kept through suspension, <c>null</c> when there is no lapse.</summary>
    public LapseCauses? LapseCause { get; set; }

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
    ///     Has a live holder: exactly when the account is not <see cref="Frozen" />. Its holder is there, not logically
    ///     deleted, and not suspended for their erasure. The billing pass emails only such a holder (ruling 10).
    /// </summary>
    public static Expression<Func<CustomerAccount, bool>> LiveHolder { get; } = account =>
        account.PersonId != null && !account.Person!.IsDeleted &&
        (account.Person.ErasureRequestedAt == null || account.Person.ErasureBlockedReason != null);

    /// <summary>
    ///     In force at <paramref name="now" /> (FR-BI-02): <c>Active</c>, on a plan, with a holder, and not on a free
    ///     grant that has ended.
    /// </summary>
    public bool IsActiveAt(DateTime now) =>
        Status == CustomerAccountStatuses.Active && PlanId is not null && PersonId is not null &&
        (!IsComplimentary || ComplimentaryUntil is null || ComplimentaryUntil > now);

    /// <summary>
    ///     The status shown at <paramref name="now" />: an <c>Active</c> account on a free grant that has ended reads as
    ///     <c>PastDue</c> until the billing pass starts its grace; any other <c>Active</c> account that is not in force
    ///     reads as <c>NoPlan</c>.
    /// </summary>
    public CustomerAccountStatuses EffectiveStatusAt(DateTime now)
    {
        if (Status != CustomerAccountStatuses.Active || IsActiveAt(now))
        {
            return Status;
        }

        return PlanId is not null && PersonId is not null && IsComplimentary && ComplimentaryUntil <= now
            ? CustomerAccountStatuses.PastDue
            : CustomerAccountStatuses.NoPlan;
    }

    /// <summary>
    ///     Starts the grace period at <paramref name="start" />: the account is <c>PastDue</c>. A grace that runs, and
    ///     the cause it began with, are kept.
    /// </summary>
    public void StartGrace(DateTime start, TimeSpan grace, LapseCauses cause)
    {
        Status = CustomerAccountStatuses.PastDue;
        GraceEndsAt ??= start + grace;
        LapseCause ??= cause;
    }

    /// <summary>
    ///     Suspends the account at <paramref name="now" />, due for deletion after <paramref name="deletion" />. The
    ///     subscription is forgotten: an account whose grace ends holds none at the provider (it ended, or there was
    ///     only a free grant), so the pass calls no provider.
    /// </summary>
    public void Suspend(DateTime now, TimeSpan deletion)
    {
        Status = CustomerAccountStatuses.Suspended;
        SuspendedAt = now;
        DeletionDueAt = now + deletion;
        GraceEndsAt = null;
        BillingSubscriptionId = null;
        BillingCycle = null;
    }

    /// <summary>
    ///     Takes the account off its plan and ends any lapse. The provider's customer id is kept, so the portal still
    ///     shows the invoices.
    /// </summary>
    public void ReturnToNoPlan()
    {
        Status = CustomerAccountStatuses.NoPlan;
        CancelsAtPeriodEnd = false;
        PlanId = null;
        BillingCycle = null;
        CurrentPeriodEndsAt = null;
        IsComplimentary = false;
        ComplimentaryUntil = null;
        ClearLapse();
    }

    /// <summary>
    ///     A payment is overdue and the provider is retrying it: the account is <c>PastDue</c> with no grace of
    ///     Heimdall's, since the provider decides the outcome (FR-BI-20). A grace already running is left as it is.
    /// </summary>
    public void MarkPaymentFailed()
    {
        Status = CustomerAccountStatuses.PastDue;
        LapseCause ??= LapseCauses.PaymentFailed;
    }

    /// <summary>
    ///     The provider suspended the subscription (it gave up on the payment, or a dispute was lost): the account is
    ///     <c>Suspended</c> from <paramref name="now" />, with no deletion date. The subscription is kept: only its
    ///     cancellation starts the countdown (<see cref="StartDeletionCountdown" />).
    /// </summary>
    public void SuspendForNonPayment(DateTime now)
    {
        Status = CustomerAccountStatuses.Suspended;
        SuspendedAt = now;
        DeletionDueAt = null;
        GraceEndsAt = null;
        LapseCause ??= LapseCauses.PaymentFailed;
    }

    /// <summary>
    ///     The suspended account's subscription was canceled: its scopes are deleted after <paramref name="deletion" />
    ///     from <paramref name="now" />, and the subscription is forgotten, so a new checkout may restore the account.
    ///     It stays <c>Suspended</c>, from when it was suspended.
    /// </summary>
    public void StartDeletionCountdown(DateTime now, TimeSpan deletion)
    {
        DeletionDueAt = now + deletion;
        BillingSubscriptionId = null;
        BillingCycle = null;
    }

    /// <summary>Forgets the grace, the suspension and why they began.</summary>
    public void ClearLapse()
    {
        GraceEndsAt = null;
        SuspendedAt = null;
        DeletionDueAt = null;
        LapseCause = null;
    }

    /// <summary>Ends a free grant: the plan is kept and the account has its grace period to choose another.</summary>
    public void EndGrant(DateTime start, TimeSpan grace)
    {
        IsComplimentary = false;
        ComplimentaryUntil = null;
        StartGrace(start, grace, LapseCauses.GrantEnded);
    }

    /// <summary>
    ///     The last checkout's id, or <c>null</c> when there is none or another provider gave it: another provider's
    ///     id names nothing at this one.
    /// </summary>
    public string? PendingCheckoutIdAt(string provider) =>
        string.Equals(PendingCheckoutProvider, provider, StringComparison.Ordinal) ? PendingCheckoutId : null;

    /// <summary>Forgets the last checkout: a subscription event has settled it.</summary>
    public void ForgetCheckout()
    {
        PendingCheckoutId = null;
        PendingCheckoutProvider = null;
        PendingCheckoutAt = null;
    }

    /// <summary>Remembers the checkout just started at <paramref name="at" />, in place of any earlier one.</summary>
    public void RecordCheckout(string provider, string checkoutId, DateTime at)
    {
        PendingCheckoutId = checkoutId;
        PendingCheckoutProvider = provider;
        PendingCheckoutAt = at;
    }

    /// <summary>The customer id <paramref name="provider" /> gave, or <c>null</c> when another provider gave it.</summary>
    public string? BillingCustomerIdAt(string provider) => IsBilledBy(provider) ? BillingCustomerId : null;

    /// <summary>The subscription id <paramref name="provider" /> gave, or <c>null</c> when another provider gave it.</summary>
    public string? BillingSubscriptionIdAt(string provider) => IsBilledBy(provider) ? BillingSubscriptionId : null;

    /// <summary>
    ///     Whether the account has a subscription Heimdall still acts on (FR-BI-18): one held at
    ///     <paramref name="configuredProvider" />, the configured provider's name. With billing off
    ///     (<c>null</c>) any subscription counts: its provider still holds it, and its events resume when billing does.
    ///     One held at a provider no longer configured does not count: it can't be canceled through Heimdall, and is
    ///     canceled at that provider.
    /// </summary>
    public bool HasSubscriptionAt(string? configuredProvider) =>
        BillingSubscriptionId is not null && (configuredProvider is null || IsBilledBy(configuredProvider));

    /// <summary><see cref="HasSubscriptionAt" /> as a query predicate.</summary>
    public static Expression<Func<CustomerAccount, bool>> HasSubscriptionAtProvider(string? configuredProvider) =>
        configuredProvider is null
            ? account => account.BillingSubscriptionId != null
            : account => account.BillingSubscriptionId != null && account.BillingProvider == configuredProvider;

    /// <summary>
    ///     <see cref="HasSubscriptionAtProvider" /> asked of a person: whether they hold an account with such a
    ///     subscription. The one predicate FR-BI-18's refusals, the anonymisation pass's selection and its skip ask, so
    ///     they can't drift apart.
    /// </summary>
    public static Expression<Func<Person, bool>> HolderHasSubscriptionAtProvider(string? configuredProvider) =>
        configuredProvider is null
            ? person => person.CustomerAccount != null && person.CustomerAccount.BillingSubscriptionId != null
            : person => person.CustomerAccount != null && person.CustomerAccount.BillingSubscriptionId != null &&
                        person.CustomerAccount.BillingProvider == configuredProvider;

    private bool IsBilledBy(string provider) => string.Equals(BillingProvider, provider, StringComparison.Ordinal);

    /// <summary>
    ///     Whether a subscription in <paramref name="state" /> changes the account at <paramref name="now" /> (FR-BI-17).
    ///     A <c>Suspended</c> account is changed by an <c>Active</c> one, which restores it, and by an <c>Ended</c> one
    ///     only while it still holds a subscription, whose cancellation starts the deletion countdown; any other is late,
    ///     and re-attaching a forgotten subscription would refuse the customer the checkout that pays and restores. An
    ///     account whose free grant is in force (<see cref="GrantInForceAt" />) is not changed by a <c>PastDue</c> or
    ///     <c>Suspended</c> one (ruling AD): a grant kept the subscription it was made over, and its lapse would undo the
    ///     grant. An <c>Ended</c> one is still taken, and leaves the grant as it is; an <c>Active</c> one replaces the
    ///     grant with the paid plan.
    /// </summary>
    public bool TakesSubscriptionState(SubscriptionStates state, DateTime now) =>
        Status == CustomerAccountStatuses.Suspended
            ? state == SubscriptionStates.Active || (state == SubscriptionStates.Ended && BillingSubscriptionId is not null)
            : state is not (SubscriptionStates.PastDue or SubscriptionStates.Suspended) || !GrantInForceAt(now);

    /// <summary>
    ///     Whether <paramref name="state" /> ends a subscription this suspended account doesn't hold, which changes
    ///     nothing: a suspended account counts down only for the subscription it holds, so a late cancel for an old one,
    ///     or one for a subscription another provider gave, is ignored.
    /// </summary>
    public bool IgnoresEnding(SubscriptionStates state, string subscriptionId) =>
        Status == CustomerAccountStatuses.Suspended && state == SubscriptionStates.Ended
                                                    && BillingSubscriptionId != subscriptionId;

    /// <summary>Whether a free grant keeps the account in force at <paramref name="now" />.</summary>
    public bool GrantInForceAt(DateTime now) => IsComplimentary && IsActiveAt(now);

    /// <summary>
    ///     Moves the account to what the provider says about its subscription, and returns the status it had.
    ///     <c>Active</c> puts the account on the plan, ends a free grant and clears any lapse; <c>PastDue</c> marks the
    ///     payment failed, with no grace; <c>Suspended</c> suspends it with no deletion date, keeping the subscription.
    ///     <c>Ended</c> on a suspended account holding that subscription starts the deletion countdown after
    ///     <paramref name="deletion" />; otherwise it forgets the subscription and, unless a free grant is in force,
    ///     gives an <c>Active</c> account, or a <c>PastDue</c> one with no grace running, its
    ///     <paramref name="grace" /> to choose a plan. The ids are stored with the provider that gave them, and a
    ///     customer id another provider gave is not kept. Any pending checkout is forgotten. It leaves
    ///     <see cref="LastBillingEventAt" /> to the caller. What a <c>Suspended</c> account, or one on a free grant,
    ///     takes is <see cref="TakesSubscriptionState" />'s.
    /// </summary>
    public CustomerAccountStatuses ApplySubscription(
        SubscriptionSnapshot snapshot, DateTime now, TimeSpan grace, TimeSpan deletion)
    {
        var previous = Status;

        if (!TakesSubscriptionState(snapshot.State, now))
        {
            return previous;
        }

        if (IgnoresEnding(snapshot.State, snapshot.SubscriptionId))
        {
            return previous;
        }

        // The checkout has turned into a subscription the provider now speaks of: nothing is left to guard.
        ForgetCheckout();

        if (snapshot.State != SubscriptionStates.Ended)
        {
            BillingCustomerId = snapshot.CustomerId ?? BillingCustomerIdAt(snapshot.Provider);
            BillingSubscriptionId = snapshot.SubscriptionId;
            BillingProvider = snapshot.Provider;
            CancelsAtPeriodEnd = snapshot.CancelsAtPeriodEnd;
        }
        else
        {
            CancelsAtPeriodEnd = false;
        }

        switch (snapshot.State)
        {
            case SubscriptionStates.Active:
                Status = CustomerAccountStatuses.Active;
                PlanId = snapshot.PlanId;
                BillingCycle = snapshot.Cycle;
                CurrentPeriodEndsAt = snapshot.PeriodEndsAt;
                IsComplimentary = false;
                ComplimentaryUntil = null;
                ClearLapse();
                break;

            case SubscriptionStates.PastDue:
                if (Status is CustomerAccountStatuses.Active or CustomerAccountStatuses.PastDue)
                {
                    MarkPaymentFailed();
                }

                break;

            case SubscriptionStates.Suspended:
                if (Status is CustomerAccountStatuses.Active or CustomerAccountStatuses.PastDue)
                {
                    SuspendForNonPayment(now);
                }

                break;

            case SubscriptionStates.Ended when Status == CustomerAccountStatuses.Suspended:
                StartDeletionCountdown(now, deletion);
                break;

            case SubscriptionStates.Ended:
                BillingSubscriptionId = null;
                BillingCycle = null;

                if (Status == CustomerAccountStatuses.Active && !GrantInForceAt(now))
                {
                    StartGrace(now, grace, LapseCauses.SubscriptionEnded);
                }
                else if (Status == CustomerAccountStatuses.PastDue && GraceEndsAt is null)
                {
                    GraceEndsAt = now + grace;
                    LapseCause = LapseCauses.SubscriptionEnded;
                }

                break;
        }

        return previous;
    }
}
