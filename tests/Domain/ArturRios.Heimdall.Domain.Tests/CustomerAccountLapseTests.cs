using ArturRios.Heimdall.Domain.Billing;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Domain.Tests;

// The lapse states of a customer account (stage 2c): grace, suspension and the return to no plan.
public class CustomerAccountLapseTests
{
    private static readonly DateTime s_now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan s_grace = TimeSpan.FromDays(14);
    private static readonly TimeSpan s_deletion = TimeSpan.FromDays(90);

    private static CustomerAccount Account(
        CustomerAccountStatuses status = CustomerAccountStatuses.Active, bool complimentary = false,
        DateTime? until = null) => new()
        {
            Status = status,
            PlanId = 2,
            PersonId = 7,
            IsComplimentary = complimentary,
            ComplimentaryUntil = until,
            BillingCustomerId = "cus_1",
            BillingSubscriptionId = "sub_1",
            BillingProvider = "acme",
            BillingCycle = BillingCycles.Monthly,
            CurrentPeriodEndsAt = s_now.AddDays(10)
        };

    private static SubscriptionSnapshot Snapshot(SubscriptionStates state) =>
        new("sub_1", "cus_1", state, 2, BillingCycles.Yearly, s_now.AddDays(30), "acme");

    [UnitFact]
    public void GivenActive_WhenGraceStarts_ThenPastDueWithGraceAndCause()
    {
        var account = Account();

        account.StartGrace(s_now, s_grace, LapseCauses.PaymentFailed);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(s_now + s_grace, account.GraceEndsAt);
        Assert.Equal(LapseCauses.PaymentFailed, account.LapseCause);
    }

    [UnitFact]
    public void GivenPastDueWithGrace_WhenGraceStartsAgain_ThenGraceAndCauseAreKept()
    {
        var account = Account(CustomerAccountStatuses.PastDue);
        var grace = s_now.AddDays(3);
        account.GraceEndsAt = grace;
        account.LapseCause = LapseCauses.SubscriptionEnded;

        account.StartGrace(s_now, s_grace, LapseCauses.PaymentFailed);

        Assert.Equal(grace, account.GraceEndsAt);
        Assert.Equal(LapseCauses.SubscriptionEnded, account.LapseCause);
    }

    [UnitFact]
    public void GivenPastDue_WhenSuspended_ThenDeletionDueAfterTheDeletionPeriodAndGraceCleared()
    {
        var account = Account(CustomerAccountStatuses.PastDue);
        account.GraceEndsAt = s_now.AddDays(-1);
        account.LapseCause = LapseCauses.PaymentFailed;

        account.Suspend(s_now, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Suspended, account.Status);
        Assert.Equal(s_now, account.SuspendedAt);
        Assert.Equal(s_now + s_deletion, account.DeletionDueAt);
        Assert.Null(account.GraceEndsAt);
        Assert.Null(account.BillingSubscriptionId);
        Assert.Null(account.BillingCycle);
        Assert.Equal(LapseCauses.PaymentFailed, account.LapseCause);
    }

    [UnitFact]
    public void GivenSuspended_WhenReturnedToNoPlan_ThenPlanAndLapseClearedAndCustomerIdKept()
    {
        var account = Account(CustomerAccountStatuses.PastDue, true, s_now.AddDays(-1));
        account.Suspend(s_now, s_deletion);
        account.LapseCause = LapseCauses.GrantEnded;

        account.ReturnToNoPlan();

        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.Null(account.PlanId);
        Assert.Null(account.BillingCycle);
        Assert.Null(account.CurrentPeriodEndsAt);
        Assert.False(account.IsComplimentary);
        Assert.Null(account.ComplimentaryUntil);
        Assert.Null(account.GraceEndsAt);
        Assert.Null(account.SuspendedAt);
        Assert.Null(account.DeletionDueAt);
        Assert.Null(account.LapseCause);
        Assert.Equal("cus_1", account.BillingCustomerId);
    }

    [UnitFact]
    public void GivenAGrant_WhenEnded_ThenPastDueWithGrantEndedAndThePlanKept()
    {
        var account = Account(complimentary: true, until: s_now.AddDays(5));

        account.EndGrant(s_now, s_grace);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(2, account.PlanId);
        Assert.False(account.IsComplimentary);
        Assert.Null(account.ComplimentaryUntil);
        Assert.Equal(s_now + s_grace, account.GraceEndsAt);
        Assert.Equal(LapseCauses.GrantEnded, account.LapseCause);
    }

    [UnitFact]
    public void GivenSuspended_WhenAnActiveSubscriptionIsApplied_ThenActiveAndTheLapseIsCleared()
    {
        var account = Account(CustomerAccountStatuses.PastDue);
        account.StartGrace(s_now, s_grace, LapseCauses.PaymentFailed);
        account.Suspend(s_now, s_deletion);

        account.ApplySubscription(Snapshot(SubscriptionStates.Active), s_now, s_grace);

        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Null(account.GraceEndsAt);
        Assert.Null(account.SuspendedAt);
        Assert.Null(account.DeletionDueAt);
        Assert.Null(account.LapseCause);
    }

    [UnitFact]
    public void GivenActive_WhenPastDueIsApplied_ThenTheCauseIsPaymentFailed()
    {
        var account = Account();

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now, s_grace);

        Assert.Equal(LapseCauses.PaymentFailed, account.LapseCause);
        Assert.Equal(s_now + s_grace, account.GraceEndsAt);
    }

    [UnitFact]
    public void GivenActivePaid_WhenEndedIsApplied_ThenTheCauseIsSubscriptionEnded()
    {
        var account = Account();

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), s_now, s_grace);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(LapseCauses.SubscriptionEnded, account.LapseCause);
    }

    [UnitFact]
    public void GivenSuspended_WhenPastDueIsApplied_ThenNothingChanges()
    {
        var account = Account(CustomerAccountStatuses.PastDue);
        account.StartGrace(s_now, s_grace, LapseCauses.SubscriptionEnded);
        account.Suspend(s_now, s_deletion);

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now.AddDays(1), s_grace);

        Assert.Equal(CustomerAccountStatuses.Suspended, account.Status);
        Assert.Null(account.GraceEndsAt);
        Assert.Equal(s_now, account.SuspendedAt);
        Assert.Equal(s_now + s_deletion, account.DeletionDueAt);
        Assert.Equal(LapseCauses.SubscriptionEnded, account.LapseCause);
    }

    [UnitTheory]
    [InlineData(SubscriptionStates.PastDue)]
    [InlineData(SubscriptionStates.Ended)]
    public void GivenSuspended_WhenANonActiveStateIsApplied_ThenTheAccountIsUntouched(SubscriptionStates state)
    {
        // Given — suspended, its subscription canceled and forgotten, with a checkout open to pay again
        var account = Account(CustomerAccountStatuses.PastDue);
        account.StartGrace(s_now, s_grace, LapseCauses.PaymentFailed);
        account.Suspend(s_now, s_deletion);
        account.RecordCheckout("acme", "txn_new");
        var before = (account.BillingSubscriptionId, account.BillingProvider, account.BillingCustomerId,
            account.BillingCycle, account.PendingCheckoutId, account.PendingCheckoutProvider);

        // When — the canceled subscription's late event, its canceled event lost
        account.ApplySubscription(Snapshot(state), s_now.AddDays(1), s_grace);

        // Then — the subscription is not re-attached, so the customer may still check out
        Assert.Equal(CustomerAccountStatuses.Suspended, account.Status);
        Assert.Null(account.BillingSubscriptionId);
        Assert.Equal(
            before,
            (account.BillingSubscriptionId, account.BillingProvider, account.BillingCustomerId, account.BillingCycle,
                account.PendingCheckoutId, account.PendingCheckoutProvider));
        Assert.Equal(s_now, account.SuspendedAt);
        Assert.Equal(s_now + s_deletion, account.DeletionDueAt);
    }

    [UnitFact]
    public void GivenALapsedGrant_WhenTheEffectiveStatusIsRead_ThenPastDue()
    {
        var account = Account(complimentary: true, until: s_now.AddMinutes(-1));

        Assert.Equal(CustomerAccountStatuses.PastDue, account.EffectiveStatusAt(s_now));
    }

    [UnitFact]
    public void GivenActiveWithNoPlan_WhenTheEffectiveStatusIsRead_ThenNoPlan()
    {
        var account = Account();
        account.PlanId = null;

        Assert.Equal(CustomerAccountStatuses.NoPlan, account.EffectiveStatusAt(s_now));
    }
}
