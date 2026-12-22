using ArturRios.Billing;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for CustomerNoticeText (stage 2c): the subject and the whole body of every row of the spec's email
// table, the days left counted from the stage's end date and the time the notice is sent (rounded up, at least
// one), and the dates in UTC as `d MMMM yyyy`.
public class CustomerNoticeTextTests
{
    private static readonly BillingOptions s_options = new()
    {
        GracePeriod = TimeSpan.FromDays(14),
        DeletionPeriod = TimeSpan.FromDays(90)
    };

    private static readonly DateTime s_date = new(2026, 12, 22, 23, 30, 0, DateTimeKind.Utc);

    private const string Restrictions =
        "your scopes keep working, but they take no new users and you can't create scopes.";

    /// <summary>Composes the notice as sent <paramref name="left" /> before its date: by default its kind's own offset.</summary>
    private static (string Subject, string Body) Compose(
        CustomerNoticeKinds kind, LapseCauses? cause = null, int? users = null, int? maxUsers = null,
        BillingOptions? options = null, TimeSpan? left = null) =>
        CustomerNoticeText.Compose(
            new CustomerNoticeContent(kind, "Ada", cause, s_date, users, maxUsers,
                s_date - (left ?? TimeSpan.FromDays(Offset(kind)))),
            options ?? s_options);

    private static int Offset(CustomerNoticeKinds kind) => kind switch
    {
        CustomerNoticeKinds.GraceStarted => 14,
        CustomerNoticeKinds.GraceSevenDaysLeft => 7,
        CustomerNoticeKinds.GraceTwoDaysLeft => 2,
        CustomerNoticeKinds.Suspended => 90,
        CustomerNoticeKinds.DeletionThirtyDaysLeft => 30,
        CustomerNoticeKinds.DeletionSevenDaysLeft => 7,
        _ => 0
    };

    [UnitFact]
    public void GivenGraceStartedForAFailedPayment_WhenComposed_ThenTheSpecsDayZeroCopy()
    {
        var (subject, body) = Compose(CustomerNoticeKinds.GraceStarted, LapseCauses.PaymentFailed);

        Assert.Equal("Your payment didn't go through", subject);
        Assert.Equal(
            "Hello Ada,\n\nYour payment didn't go through. You have 14 days to update it.\n\n"
            + $"Until 22 December 2026, {Restrictions} Sign in to Heimdall and open Billing to update your payment method.",
            body);
    }

    [UnitFact]
    public void GivenGraceStartedWithoutACause_WhenComposed_ThenItReadsAsAFailedPayment()
    {
        var (subject, _) = Compose(CustomerNoticeKinds.GraceStarted);

        Assert.Equal("Your payment didn't go through", subject);
    }

    [UnitFact]
    public void GivenGraceStartedForAnEndedSubscription_WhenComposed_ThenTheSpecsCopy()
    {
        var (subject, body) = Compose(CustomerNoticeKinds.GraceStarted, LapseCauses.SubscriptionEnded);

        Assert.Equal("Your subscription has ended", subject);
        Assert.Equal(
            "Hello Ada,\n\nYour subscription has ended. You have 14 days to choose a plan.\n\n"
            + $"Until 22 December 2026, {Restrictions} Sign in to Heimdall and open Billing to choose a plan.",
            body);
    }

    [UnitFact]
    public void GivenGraceStartedForAnEndedGrant_WhenComposed_ThenTheSpecsCopy()
    {
        var (subject, body) = Compose(CustomerNoticeKinds.GraceStarted, LapseCauses.GrantEnded);

        Assert.Equal("Your free plan has ended", subject);
        Assert.Equal(
            "Hello Ada,\n\nYour free plan has ended. You have 14 days to choose a plan.\n\n"
            + $"Until 22 December 2026, {Restrictions} Sign in to Heimdall and open Billing to choose a plan.",
            body);
    }

    [UnitTheory]
    [InlineData(CustomerNoticeKinds.GraceSevenDaysLeft, 7, LapseCauses.PaymentFailed, "update your payment method")]
    [InlineData(CustomerNoticeKinds.GraceTwoDaysLeft, 2, LapseCauses.GrantEnded, "choose a plan")]
    public void GivenAGraceReminder_WhenComposed_ThenTheDaysLeftAndTheAction(
        CustomerNoticeKinds kind, int days, LapseCauses cause, string action)
    {
        var (subject, body) = Compose(kind, cause);

        Assert.Equal($"{days} days left to keep your scopes working", subject);
        Assert.Equal(
            $"Hello Ada,\n\nYour account has {days} days left before it is suspended, on 22 December 2026. "
            + "Once it is suspended, the apps using your scopes can't sign anyone in. "
            + $"Sign in to Heimdall and open Billing to {action}.",
            body);
    }

    [UnitFact]
    public void GivenSuspended_WhenComposed_ThenTheDeletionDateAndWhatStillWorks()
    {
        var (subject, body) = Compose(CustomerNoticeKinds.Suspended);

        Assert.Equal("Your account is suspended", subject);
        Assert.Equal(
            "Hello Ada,\n\nYour account is suspended. Your data will be deleted in 90 days, on 22 December 2026; choose a plan before then to restore everything.\n\n"
            + "Until then, the apps using your scopes can't sign anyone in. You can still sign in to Heimdall to view, export and delete the people, Google users and applications in your scopes.",
            body);
    }

    [UnitTheory]
    [InlineData(CustomerNoticeKinds.DeletionThirtyDaysLeft, 30)]
    [InlineData(CustomerNoticeKinds.DeletionSevenDaysLeft, 7)]
    public void GivenADeletionReminder_WhenComposed_ThenTheDaysLeftAndTheDeletionDate(
        CustomerNoticeKinds kind, int days)
    {
        var (subject, body) = Compose(kind);

        Assert.Equal($"{days} days until your scopes are deleted", subject);
        Assert.Equal(
            $"Hello Ada,\n\nYour account is still suspended. In {days} days, on 22 December 2026, every scope it pays for will be deleted, "
            + "with everyone and everything in it. Sign in to Heimdall and open Billing to choose a plan and restore everything.",
            body);
    }

    [UnitFact]
    public void GivenScopesDeleted_WhenComposed_ThenTheSuspensionDateAndNoPlanChosen()
    {
        var (subject, body) = Compose(CustomerNoticeKinds.ScopesDeleted);

        Assert.Equal("Your scopes have been deleted", subject);
        Assert.Equal(
            "Hello Ada,\n\nYour scopes have been deleted.\n\n"
            + "Your account was suspended on 22 December 2026 and no plan was chosen before its deletion date, so every scope it paid for was deleted with everything in it. "
            + "Your own Heimdall account remains: you can choose a plan and start again.",
            body);
    }

    [UnitFact]
    public void GivenPlanFull_WhenComposed_ThenTheUsersAndTheLimit()
    {
        var (subject, body) = Compose(CustomerNoticeKinds.PlanFull, users: 105, maxUsers: 100);

        Assert.Equal("Your plan is full", subject);
        Assert.Equal(
            "Hello Ada,\n\nYour plan is full.\n\n"
            + "Your scopes have 105 users, your plan's limit of 100, so the apps using them take no new users. "
            + "Existing users can still sign in. Sign in to Heimdall and open Billing to choose a larger plan.",
            body);
    }

    [UnitFact]
    public void GivenAPassThatWasDown_WhenTheSevenDaysReminderIsSentWithFourDaysLeft_ThenItSaysFour()
    {
        var (subject, body) = Compose(CustomerNoticeKinds.GraceSevenDaysLeft, LapseCauses.PaymentFailed,
            left: TimeSpan.FromDays(4));

        Assert.Equal("4 days left to keep your scopes working", subject);
        Assert.Contains("Your account has 4 days left before it is suspended, on 22 December 2026.", body);
    }

    [UnitFact]
    public void GivenADeletionReminderSentLate_WhenComposed_ThenTheSubjectAndBodySayTheDaysLeft()
    {
        var (subject, body) = Compose(CustomerNoticeKinds.DeletionThirtyDaysLeft, left: TimeSpan.FromDays(26));

        Assert.Equal("26 days until your scopes are deleted", subject);
        Assert.Contains("In 26 days, on 22 December 2026, every scope", body);
    }

    [UnitFact]
    public void GivenAnAccountMetMidGrace_WhenGraceStartedIsComposed_ThenTheDaysLeftNotTheWholeGrace()
    {
        // Given — a 2b account already PastDue, five days from its grace's end when the pass first meets it
        var (_, body) = Compose(CustomerNoticeKinds.GraceStarted, LapseCauses.PaymentFailed,
            left: TimeSpan.FromDays(5));

        Assert.Contains("You have 5 days to update it.\n\nUntil 22 December 2026,", body);
    }

    [UnitFact]
    public void GivenPartOfADayLeft_WhenComposed_ThenRoundedUp()
    {
        var (subject, body) = Compose(CustomerNoticeKinds.GraceTwoDaysLeft, LapseCauses.PaymentFailed,
            left: TimeSpan.FromHours(36));

        Assert.Equal("2 days left to keep your scopes working", subject);
        Assert.Contains("has 2 days left", body);
    }

    [UnitTheory]
    [InlineData(10)]
    [InlineData(0)]
    [InlineData(-3)]
    public void GivenADayOrLessLeft_WhenComposed_ThenOneDaySingular(int hours)
    {
        var (subject, body) = Compose(CustomerNoticeKinds.GraceTwoDaysLeft, LapseCauses.PaymentFailed,
            left: TimeSpan.FromHours(hours));

        Assert.Equal("1 day left to keep your scopes working", subject);
        Assert.Contains("Your account has 1 day left before it is suspended", body);
    }

    [UnitFact]
    public void GivenADateOfUnspecifiedKind_WhenComposed_ThenItIsReadAsUtc()
    {
        // Given — 23:30 with no kind: converted as local time west of UTC, it would read as the next day
        var date = new DateTime(2026, 12, 22, 23, 30, 0, DateTimeKind.Unspecified);

        var (_, body) = CustomerNoticeText.Compose(
            new CustomerNoticeContent(CustomerNoticeKinds.ScopesDeleted, "Ada", Date: date), s_options);

        Assert.Contains("suspended on 22 December 2026 and", body);
    }

    [UnitFact]
    public void GivenANoticeThatCountsDaysWithoutItsSendingTime_WhenComposed_ThenItThrows()
    {
        Assert.Throws<ArgumentException>(() => CustomerNoticeText.Compose(
            new CustomerNoticeContent(CustomerNoticeKinds.GraceStarted, "Ada", Date: s_date), s_options));
    }
}
