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
    public void GivenPastDueHoldingASubscription_WhenReturnedToNoPlan_ThenTheSubscriptionIdsAreLeftAsTheyWere()
    {
        // Given — a grace ended on an account billed for no scope: the pass canceled the subscription at the provider,
        // and returns the account to no plan without suspending it, so its ids are still held
        var account = Account(CustomerAccountStatuses.PastDue);
        account.StartGrace(s_now, s_grace, LapseCauses.PaymentFailed);

        // When
        account.ReturnToNoPlan();

        // Then — ReturnToNoPlan leaves the provider's ids alone; the billing pass forgets the subscription itself,
        // right after it (RunCustomerBillingCommandHandler, the no-scope branch of step 2)
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
        Assert.Equal("acme", account.BillingProvider);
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
