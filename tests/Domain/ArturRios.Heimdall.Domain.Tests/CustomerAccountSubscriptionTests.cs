using ArturRios.Heimdall.Domain.Billing;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Domain.Tests;

// How a provider's word about a subscription moves a customer account (stage 2b).
public class CustomerAccountSubscriptionTests
{
    private static readonly DateTime s_now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan s_grace = TimeSpan.FromDays(14);

    private static CustomerAccount Account(
        CustomerAccountStatuses status = CustomerAccountStatuses.NoPlan, long? planId = null,
        bool complimentary = false, DateTime? until = null) => new()
        {
            Status = status,
            PlanId = planId,
            PersonId = 7,
            IsComplimentary = complimentary,
            ComplimentaryUntil = until
        };

    private static SubscriptionSnapshot Snapshot(
        SubscriptionStates state, string? customerId = "cus_1", long? planId = 2,
        BillingCycles? cycle = BillingCycles.Yearly, DateTime? periodEndsAt = null, string provider = Provider) =>
        new("sub_1", customerId, state, planId, cycle, periodEndsAt ?? s_now.AddDays(30), provider);

    private const string Provider = "acme";

    private static readonly TimeSpan s_deletion = TimeSpan.FromDays(90);

    /// <summary>An account on a paid plan, holding its subscription at <see cref="Provider" />.</summary>
    private static CustomerAccount PaidAccount(CustomerAccountStatuses status = CustomerAccountStatuses.Active) => new()
    {
        Status = status,
        PlanId = 2,
        PersonId = 7,
        BillingCustomerId = "cus_1",
        BillingSubscriptionId = "sub_1",
        BillingProvider = Provider,
        BillingCycle = BillingCycles.Monthly,
        CurrentPeriodEndsAt = s_now.AddDays(10)
    };

    [UnitFact]
    public void GivenNoPlan_WhenActive_ThenActiveOnThePlanWithTheSubscription()
    {
        var account = Account();

        account.ApplySubscription(Snapshot(SubscriptionStates.Active), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Equal(2, account.PlanId);
        Assert.Equal(BillingCycles.Yearly, account.BillingCycle);
        Assert.Equal(s_now.AddDays(30), account.CurrentPeriodEndsAt);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
        Assert.Equal("cus_1", account.BillingCustomerId);
        Assert.Null(account.GraceEndsAt);
        Assert.Null(account.LastBillingEventAt);
    }

    [UnitFact]
    public void GivenAComplimentaryAccount_WhenActive_ThenTheGrantIsCleared()
    {
        var account = Account(CustomerAccountStatuses.Active, 1, true, s_now.AddDays(10));

        account.ApplySubscription(Snapshot(SubscriptionStates.Active), s_now, s_grace, s_deletion);

        Assert.False(account.IsComplimentary);
        Assert.Null(account.ComplimentaryUntil);
    }

    [UnitFact]
    public void GivenActive_WhenPastDue_ThenPastDueWithoutGrace()
    {
        // Moneta retries the payment and decides the outcome itself: Heimdall starts no grace of its own (FR-BI-20).
        var account = Account(CustomerAccountStatuses.Active, 2);

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Null(account.GraceEndsAt);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenPastDueWithGrace_WhenPastDueAgain_ThenTheGraceIsKept()
    {
        var account = Account(CustomerAccountStatuses.PastDue, 2);
        var grace = s_now.AddDays(3);
        account.GraceEndsAt = grace;

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(grace, account.GraceEndsAt);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenPastDue_WhenActive_ThenActiveAndGraceCleared()
    {
        var account = Account(CustomerAccountStatuses.PastDue, 2);
        account.GraceEndsAt = s_now.AddDays(3);

        account.ApplySubscription(Snapshot(SubscriptionStates.Active), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Null(account.GraceEndsAt);
    }

    [UnitFact]
    public void GivenActivePaid_WhenEnded_ThenPastDueAndTheSubscriptionIsForgotten()
    {
        var account = Account(CustomerAccountStatuses.Active, 2);
        account.BillingSubscriptionId = "sub_1";
        account.BillingCycle = BillingCycles.Monthly;
        account.BillingCustomerId = "cus_1";

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended, customerId: null), s_now, s_grace, s_deletion);

        Assert.Equal("cus_1", account.BillingCustomerId);
        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(s_now + s_grace, account.GraceEndsAt);
        Assert.Null(account.BillingSubscriptionId);
        Assert.Null(account.BillingCycle);
    }

    [UnitFact]
    public void GivenActiveComplimentaryInForce_WhenEnded_ThenStillActive()
    {
        var account = Account(CustomerAccountStatuses.Active, 1, true, s_now.AddDays(10));
        account.BillingSubscriptionId = "sub_1";
        account.BillingCustomerId = "cus_1";

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), s_now, s_grace, s_deletion);

        Assert.Equal("cus_1", account.BillingCustomerId);
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Null(account.GraceEndsAt);
        Assert.Null(account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenPastDue_WhenEnded_ThenTheRunningGraceIsLeft()
    {
        var account = Account(CustomerAccountStatuses.PastDue, 2);
        var grace = s_now.AddDays(3);
        account.GraceEndsAt = grace;
        account.BillingSubscriptionId = "sub_1";

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(grace, account.GraceEndsAt);
        Assert.Null(account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenNoPlan_WhenPastDue_ThenNothingChanges()
    {
        var account = Account();

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.Null(account.GraceEndsAt);
        Assert.Null(account.PlanId);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
        Assert.Equal("cus_1", account.BillingCustomerId);
    }

    // Ruling AD: a free grant in force is not undone by a past-due subscription — one a grant left behind while billing
    // was off, or at a provider since retired — as it is not by an ended one. The event is not taken at all: the account
    // keeps what it had, its grant included, and the pass has no grace to end and nothing to cancel and suspend.
    [UnitTheory]
    [InlineData(null)]
    [InlineData(10)]
    public void GivenActiveComplimentaryInForce_WhenPastDue_ThenNotTakenAndTheAccountIsUntouched(int? daysLeft)
    {
        // Given
        var account = Account(CustomerAccountStatuses.Active, 1, true, daysLeft is { } days ? s_now.AddDays(days) : null);
        account.BillingSubscriptionId = "sub_1";
        account.BillingProvider = Provider;
        account.RecordCheckout(Provider, "txn_open", DateTime.UtcNow);

        // When
        var takes = account.TakesSubscriptionState(SubscriptionStates.PastDue, s_now);
        var previous = account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now, s_grace, s_deletion);

        // Then
        Assert.False(takes);
        Assert.Equal(CustomerAccountStatuses.Active, previous);
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.True(account.IsComplimentary);
        Assert.Equal(1, account.PlanId);
        Assert.Null(account.GraceEndsAt);
        Assert.Null(account.LapseCause);
        Assert.Equal("txn_open", account.PendingCheckoutId);
    }

    [UnitTheory]
    [InlineData(SubscriptionStates.Active)]
    [InlineData(SubscriptionStates.Ended)]
    public void GivenActiveComplimentaryInForce_WhenActiveOrEnded_ThenTaken(SubscriptionStates state)
    {
        var account = Account(CustomerAccountStatuses.Active, 1, true, s_now.AddDays(10));

        Assert.True(account.TakesSubscriptionState(state, s_now));
    }

    [UnitFact]
    public void GivenActiveComplimentaryExpired_WhenPastDue_ThenPastDueWithoutGrace()
    {
        var account = Account(CustomerAccountStatuses.Active, 1, true, s_now.AddDays(-1));
        account.BillingSubscriptionId = "sub_1";

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Null(account.GraceEndsAt);
        Assert.Equal(LapseCauses.PaymentFailed, account.LapseCause);
    }

    [UnitFact]
    public void GivenActiveComplimentaryExpired_WhenEnded_ThenPastDueWithGrace()
    {
        var account = Account(CustomerAccountStatuses.Active, 1, true, s_now.AddDays(-1));
        account.BillingSubscriptionId = "sub_1";

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(s_now + s_grace, account.GraceEndsAt);
    }

    [UnitFact]
    public void GivenACustomerId_WhenActiveWithoutOne_ThenTheKnownOneIsKept()
    {
        var account = Account();
        account.BillingCustomerId = "cus_known";
        account.BillingProvider = Provider;

        account.ApplySubscription(Snapshot(SubscriptionStates.Active, customerId: null), s_now, s_grace, s_deletion);

        Assert.Equal("cus_known", account.BillingCustomerId);
    }

    [UnitFact]
    public void GivenACustomerId_WhenPastDueWithoutOne_ThenTheKnownOneIsKept()
    {
        var account = Account(CustomerAccountStatuses.Active, 2);
        account.BillingCustomerId = "cus_known";
        account.BillingProvider = Provider;

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue, customerId: null), s_now, s_grace, s_deletion);

        Assert.Equal("cus_known", account.BillingCustomerId);
    }

    [UnitTheory]
    [InlineData(CustomerAccountStatuses.NoPlan, SubscriptionStates.Active)]
    [InlineData(CustomerAccountStatuses.Active, SubscriptionStates.PastDue)]
    [InlineData(CustomerAccountStatuses.PastDue, SubscriptionStates.Ended)]
    [InlineData(CustomerAccountStatuses.Suspended, SubscriptionStates.Active)]
    public void GivenAnyChange_WhenApplied_ThenThePreviousStatusIsReturned(
        CustomerAccountStatuses before, SubscriptionStates state)
    {
        var account = Account(before, 2);

        var previous = account.ApplySubscription(Snapshot(state), s_now, s_grace, s_deletion);

        Assert.Equal(before, previous);
    }

    [UnitTheory]
    [InlineData(SubscriptionStates.Active)]
    [InlineData(SubscriptionStates.PastDue)]
    public void GivenASubscription_WhenApplied_ThenTheProviderIsStoredWithTheIds(SubscriptionStates state)
    {
        var account = Account(CustomerAccountStatuses.Active, 2);

        account.ApplySubscription(Snapshot(state), s_now, s_grace, s_deletion);

        Assert.Equal("acme", account.BillingProvider);
        Assert.Equal("sub_1", account.BillingSubscriptionIdAt("acme"));
        Assert.Equal("cus_1", account.BillingCustomerIdAt("acme"));
    }

    [UnitFact]
    public void GivenAnotherProvidersCustomer_WhenActiveWithoutACustomerId_ThenTheOldCustomerIsNotKept()
    {
        // Given — a customer id the previous provider gave; the new provider knows nothing of it
        var account = Account();
        account.BillingCustomerId = "cus_old";
        account.BillingProvider = "retired";

        // When
        account.ApplySubscription(Snapshot(SubscriptionStates.Active, customerId: null), s_now, s_grace, s_deletion);

        // Then
        Assert.Null(account.BillingCustomerId);
        Assert.Equal("acme", account.BillingProvider);
    }

    [UnitFact]
    public void GivenAnEndedSubscription_WhenApplied_ThenTheCustomerAndItsProviderAreKept()
    {
        var account = Account(CustomerAccountStatuses.Active, 2);
        account.ApplySubscription(Snapshot(SubscriptionStates.Active), s_now, s_grace, s_deletion);

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), s_now, s_grace, s_deletion);

        Assert.Null(account.BillingSubscriptionId);
        Assert.Equal("cus_1", account.BillingCustomerIdAt("acme"));
        Assert.Equal("acme", account.BillingProvider);
    }

    [UnitTheory]
    [InlineData("acme", "sub_1", "cus_1")]
    [InlineData("other", null, null)]
    public void GivenIdsStoredForAProvider_WhenReadForAProvider_ThenOnlyThatProvidersAreSeen(
        string provider, string? subscriptionId, string? customerId)
    {
        // Given ids the provider "acme" gave
        var account = Account(CustomerAccountStatuses.Active, 2);
        account.BillingSubscriptionId = "sub_1";
        account.BillingCustomerId = "cus_1";
        account.BillingProvider = "acme";

        // When / Then — another provider's ids mean nothing to the configured one
        Assert.Equal(subscriptionId, account.BillingSubscriptionIdAt(provider));
        Assert.Equal(customerId, account.BillingCustomerIdAt(provider));
    }

    [UnitTheory]
    [InlineData("acme", "acme", true)]
    [InlineData("acme", "other", false)]
    [InlineData("acme", null, true)]
    [InlineData(null, "acme", false)]
    public void GivenASubscription_WhenAskedWhetherItCounts_ThenOnlyTheConfiguredProvidersOrAnyWithBillingOff(
        string? heldAt, string? configured, bool counts)
    {
        // Given — billing off (null) counts any subscription: its provider still holds it
        var account = Account(CustomerAccountStatuses.Active, 2);
        account.BillingSubscriptionId = "sub_1";
        account.BillingProvider = heldAt;

        // When
        var held = account.HasSubscriptionAt(configured);
        var queried = new[] { account }.AsQueryable().Any(CustomerAccount.HasSubscriptionAtProvider(configured));

        // Then
        Assert.Equal(counts, held);
        Assert.Equal(counts, queried);
    }

    [UnitFact]
    public void GivenNoSubscription_WhenAskedWhetherItCounts_ThenItDoesNot()
    {
        var account = Account(CustomerAccountStatuses.Active, 2);
        account.BillingProvider = "acme";

        Assert.False(account.HasSubscriptionAt("acme"));
        Assert.False(account.HasSubscriptionAt(null));
    }

    [UnitTheory]
    [InlineData(SubscriptionStates.Active)]
    [InlineData(SubscriptionStates.PastDue)]
    [InlineData(SubscriptionStates.Ended)]
    public void GivenAPendingCheckout_WhenASubscriptionIsApplied_ThenItIsForgotten(SubscriptionStates state)
    {
        var account = Account(CustomerAccountStatuses.Active, 1);
        account.RecordCheckout(Provider, "txn_1", DateTime.UtcNow);

        account.ApplySubscription(Snapshot(state), s_now, s_grace, s_deletion);

        Assert.Null(account.PendingCheckoutId);
        Assert.Null(account.PendingCheckoutProvider);
    }

    [UnitFact]
    public void GivenACheckout_WhenRecorded_ThenItIsReadOnlyForItsProvider()
    {
        var account = Account();

        account.RecordCheckout(Provider, "txn_1", DateTime.UtcNow);

        Assert.Equal("txn_1", account.PendingCheckoutIdAt(Provider));
        Assert.Null(account.PendingCheckoutIdAt("other"));
    }

    [UnitFact]
    public void GivenAPendingCheckout_WhenAnotherIsRecorded_ThenOnlyTheNewOneIsKept()
    {
        var account = Account();
        account.RecordCheckout("other", "txn_old", DateTime.UtcNow);

        account.RecordCheckout(Provider, "txn_new", DateTime.UtcNow);

        Assert.Equal("txn_new", account.PendingCheckoutId);
        Assert.Equal(Provider, account.PendingCheckoutProvider);
    }

    // Stage 2c: a lapse, and what a subscription's state does to it.

    [UnitFact]
    public void GivenSuspended_WhenAnActiveSubscriptionIsApplied_ThenActiveAndTheLapseIsCleared()
    {
        var account = PaidAccount(CustomerAccountStatuses.PastDue);
        account.StartGrace(s_now, s_grace, LapseCauses.PaymentFailed);
        account.Suspend(s_now, s_deletion);

        account.ApplySubscription(Snapshot(SubscriptionStates.Active), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Null(account.GraceEndsAt);
        Assert.Null(account.SuspendedAt);
        Assert.Null(account.DeletionDueAt);
        Assert.Null(account.LapseCause);
    }

    [UnitFact]
    public void GivenActive_WhenPastDueIsApplied_ThenTheCauseIsPaymentFailed()
    {
        var account = PaidAccount();

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now, s_grace, s_deletion);

        Assert.Equal(LapseCauses.PaymentFailed, account.LapseCause);
        Assert.Null(account.GraceEndsAt);
    }

    [UnitFact]
    public void GivenActivePaid_WhenEndedIsApplied_ThenTheCauseIsSubscriptionEnded()
    {
        var account = PaidAccount();

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(LapseCauses.SubscriptionEnded, account.LapseCause);
    }

    [UnitFact]
    public void GivenSuspended_WhenPastDueIsApplied_ThenNothingChanges()
    {
        var account = PaidAccount(CustomerAccountStatuses.PastDue);
        account.StartGrace(s_now, s_grace, LapseCauses.SubscriptionEnded);
        account.Suspend(s_now, s_deletion);

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now.AddDays(1), s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Suspended, account.Status);
        Assert.Null(account.GraceEndsAt);
        Assert.Equal(s_now, account.SuspendedAt);
        Assert.Equal(s_now + s_deletion, account.DeletionDueAt);
        Assert.Equal(LapseCauses.SubscriptionEnded, account.LapseCause);
    }

    [UnitTheory]
    [InlineData(SubscriptionStates.PastDue)]
    [InlineData(SubscriptionStates.Suspended)]
    [InlineData(SubscriptionStates.Ended)]
    public void GivenSuspended_WhenANonActiveStateIsApplied_ThenTheAccountIsUntouched(SubscriptionStates state)
    {
        // Given — suspended, its subscription canceled and forgotten, with a checkout open to pay again
        var account = PaidAccount(CustomerAccountStatuses.PastDue);
        account.StartGrace(s_now, s_grace, LapseCauses.PaymentFailed);
        account.Suspend(s_now, s_deletion);
        account.RecordCheckout("acme", "txn_new", DateTime.UtcNow);
        var before = (account.BillingSubscriptionId, account.BillingProvider, account.BillingCustomerId,
            account.BillingCycle, account.PendingCheckoutId, account.PendingCheckoutProvider);

        // When — the canceled subscription's late event, its canceled event lost
        account.ApplySubscription(Snapshot(state), s_now.AddDays(1), s_grace, s_deletion);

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

    // Moneta's own lifecycle (2026-12-17 design): PastDue while it retries, Suspended (Unpaid) when it gives up or a
    // dispute is lost, Canceled when the owner or the customer ends it. Heimdall follows it and acts only on what
    // Moneta can't: deleting the scopes once a suspended subscription is canceled.

    /// <summary>An account Moneta suspended: its subscription still held, no deletion date yet.</summary>
    private static CustomerAccount MonetaSuspendedAccount()
    {
        var account = PaidAccount(CustomerAccountStatuses.PastDue);
        account.MarkPaymentFailed();
        account.SuspendForNonPayment(s_now);

        return account;
    }

    [UnitFact]
    public void GivenActiveAccount_WhenPastDue_ThenPastDueWithPaymentFailedAndNoGrace()
    {
        var account = PaidAccount();

        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(LapseCauses.PaymentFailed, account.LapseCause);
        Assert.Null(account.GraceEndsAt);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenPastDueAccount_WhenSuspended_ThenSuspendedWithoutDeletionDateAndSubscriptionKept()
    {
        var account = PaidAccount(CustomerAccountStatuses.PastDue);
        account.MarkPaymentFailed();

        account.ApplySubscription(Snapshot(SubscriptionStates.Suspended), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Suspended, account.Status);
        Assert.Equal(s_now, account.SuspendedAt);
        Assert.Null(account.DeletionDueAt);
        Assert.Null(account.GraceEndsAt);
        Assert.Equal(LapseCauses.PaymentFailed, account.LapseCause);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
        Assert.Equal(2, account.PlanId);
    }

    [UnitFact]
    public void GivenActiveAccount_WhenSuspended_ThenSuspended()
    {
        // A lost dispute: Moneta suspends a subscription that was paid and running.
        var account = PaidAccount();

        account.ApplySubscription(Snapshot(SubscriptionStates.Suspended), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Suspended, account.Status);
        Assert.Equal(s_now, account.SuspendedAt);
        Assert.Null(account.DeletionDueAt);
        Assert.Equal(LapseCauses.PaymentFailed, account.LapseCause);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenMonetaSuspendedAccount_WhenActive_ThenActiveAndLapseCleared()
    {
        var account = MonetaSuspendedAccount();

        account.ApplySubscription(Snapshot(SubscriptionStates.Active), s_now.AddDays(2), s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Null(account.SuspendedAt);
        Assert.Null(account.DeletionDueAt);
        Assert.Null(account.LapseCause);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenMonetaSuspendedAccount_WhenEnded_ThenDeletionDueInNinetyDaysAndSubscriptionForgotten()
    {
        var account = MonetaSuspendedAccount();
        var canceledAt = s_now.AddDays(5);

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), canceledAt, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Suspended, account.Status);
        Assert.Equal(canceledAt + s_deletion, account.DeletionDueAt);
        Assert.Equal(s_now, account.SuspendedAt);
        Assert.Null(account.BillingSubscriptionId);
        Assert.Null(account.BillingCycle);
        Assert.Equal("cus_1", account.BillingCustomerId);
    }

    [UnitFact]
    public void GivenMonetaSuspendedAccount_WhenAnotherSubscriptionEnds_ThenUnchanged()
    {
        // Review focus 1: a late cancel for an old subscription never starts the countdown of the one held now.
        var account = MonetaSuspendedAccount();
        var old = new SubscriptionSnapshot("sub_old", "cus_1", SubscriptionStates.Ended, 2, BillingCycles.Monthly,
            s_now, Provider);

        account.ApplySubscription(old, s_now.AddDays(5), s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Suspended, account.Status);
        Assert.Null(account.DeletionDueAt);
        Assert.Equal("sub_1", account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenSuspendedAccountWithoutSubscription_WhenEnded_ThenUnchanged()
    {
        // Already counting down (its subscription forgotten): the late or repeated cancel changes nothing.
        var account = MonetaSuspendedAccount();
        account.StartDeletionCountdown(s_now, s_deletion);

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), s_now.AddDays(5), s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Suspended, account.Status);
        Assert.Equal(s_now + s_deletion, account.DeletionDueAt);
        Assert.Null(account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenPastDueWithoutGrace_WhenEnded_ThenGraceStartsWithSubscriptionEnded()
    {
        var account = PaidAccount(CustomerAccountStatuses.PastDue);
        account.MarkPaymentFailed();
        account.LapseCause = null;

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(s_now + s_grace, account.GraceEndsAt);
        Assert.Equal(LapseCauses.SubscriptionEnded, account.LapseCause);
        Assert.Null(account.BillingSubscriptionId);
    }

    [UnitFact]
    public void GivenPastDueAfterPaymentFailed_WhenEnded_ThenGraceStartsWithSubscriptionEnded()
    {
        // The customer canceled while a payment was overdue: the account keeps a grace to choose a plan.
        var account = PaidAccount();
        account.ApplySubscription(Snapshot(SubscriptionStates.PastDue), s_now, s_grace, s_deletion);

        account.ApplySubscription(Snapshot(SubscriptionStates.Ended), s_now.AddDays(1), s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
        Assert.Equal(s_now.AddDays(1) + s_grace, account.GraceEndsAt);
        Assert.Equal(LapseCauses.SubscriptionEnded, account.LapseCause);
    }

    [UnitFact]
    public void GivenActiveAccountOnGrant_WhenSuspended_ThenUnchanged()
    {
        var account = Account(CustomerAccountStatuses.Active, 1, true, s_now.AddDays(10));
        account.BillingSubscriptionId = "sub_1";

        account.ApplySubscription(Snapshot(SubscriptionStates.Suspended), s_now, s_grace, s_deletion);

        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Null(account.SuspendedAt);
        Assert.True(account.IsComplimentary);
    }
}
