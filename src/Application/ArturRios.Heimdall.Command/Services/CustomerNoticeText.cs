using System.Globalization;
using ArturRios.Billing;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     The exact wording of the customer notices (stage 2c), kept beside the port so the logging and Mailgun senders
///     cannot drift apart. Plain text, addressed to the account holder.
/// </summary>
public static class CustomerNoticeText
{
    private const string GraceRestrictions =
        "your scopes keep working, but they take no new users and you can't create scopes.";

    /// <summary>
    ///     Composes the subject and the body of the notice. A grace or deletion notice says how many whole days are
    ///     left until its date, counted from <see cref="CustomerNoticeContent.SentAt" /> and rounded up, at least one:
    ///     a pass that was down, or an account met mid-grace, is told the days it really has. The kind decides which
    ///     notice is sent, never the number it states.
    /// </summary>
    public static (string Subject, string Body) Compose(CustomerNoticeContent content, BillingOptions options)
    {
        var cause = content.Cause ?? LapseCauses.PaymentFailed;
        var deletion = (int)options.DeletionPeriod.TotalDays;
        var action = cause == LapseCauses.PaymentFailed ? "update your payment method" : "choose a plan";

        var (subject, text) = content.Kind switch
        {
            CustomerNoticeKinds.GraceStarted => GraceStarted(cause, DaysLeft(content), Date(content)),
            CustomerNoticeKinds.GraceSevenDaysLeft or CustomerNoticeKinds.GraceTwoDaysLeft =>
                GraceReminder(DaysLeft(content), Date(content), action),
            CustomerNoticeKinds.Suspended => (
                "Your account is suspended",
                $"Your account is suspended. Your data will be deleted in {Days(DaysLeft(content))}, on {Format(Date(content))}; pay before then to restore everything.\n\n"
                + "Until then, the apps using your scopes can't sign anyone in. You can still sign in to Heimdall to view, export and delete the people, Google users and applications in your scopes."),
            CustomerNoticeKinds.DeletionThirtyDaysLeft or CustomerNoticeKinds.DeletionSevenDaysLeft =>
                DeletionReminder(DaysLeft(content), Date(content)),
            CustomerNoticeKinds.ScopesDeleted => (
                "Your scopes have been deleted",
                $"Your scopes have been deleted.\n\nYour account was suspended on {Format(Date(content))} and not paid within {deletion} days, so every scope it paid for was deleted with everything in it. Your own Heimdall account remains: you can choose a plan and start again."),
            CustomerNoticeKinds.PlanFull => (
                "Your plan is full",
                $"Your plan is full.\n\nYour scopes have {content.Users} users, your plan's limit of {content.MaxUsers}, so the apps using them take no new users. Existing users can still sign in. Sign in to Heimdall and open Billing to choose a larger plan."),
            _ => throw new ArgumentOutOfRangeException(nameof(content), content.Kind, "Unknown customer notice kind.")
        };

        return (subject, $"Hello {content.HolderName},\n\n{text}");
    }

    private static (string Subject, string Text) GraceStarted(LapseCauses cause, int daysLeft, DateTime endsAt)
    {
        var (subject, opening, action) = cause switch
        {
            LapseCauses.SubscriptionEnded => ("Your subscription has ended",
                $"Your subscription has ended. You have {Days(daysLeft)} to choose a plan.", "choose a plan"),
            LapseCauses.GrantEnded => ("Your free plan has ended",
                $"Your free plan has ended. You have {Days(daysLeft)} to choose a plan.", "choose a plan"),
            _ => ("Your payment didn't go through",
                $"Your payment didn't go through. You have {Days(daysLeft)} to update it.", "update your payment method")
        };

        return (subject,
            $"{opening}\n\nUntil {Format(endsAt)}, {GraceRestrictions} Sign in to Heimdall and open Billing to {action}.");
    }

    private static (string Subject, string Text) GraceReminder(int daysLeft, DateTime endsAt, string action) => (
        $"{Days(daysLeft)} left to keep your scopes working",
        $"Your account has {Days(daysLeft)} left before it is suspended, on {Format(endsAt)}. Once it is suspended, the apps using your scopes can't sign anyone in. Sign in to Heimdall and open Billing to {action}.");

    private static (string Subject, string Text) DeletionReminder(int daysLeft, DateTime dueAt) => (
        $"{Days(daysLeft)} until your scopes are deleted",
        $"Your account is still suspended. In {Days(daysLeft)}, on {Format(dueAt)}, every scope it pays for will be deleted, with everyone and everything in it. Sign in to Heimdall and open Billing to choose a plan and restore everything.");

    private static DateTime Date(CustomerNoticeContent content) =>
        content.Date ?? throw new ArgumentException($"The {content.Kind} notice needs a date.", nameof(content));

    /// <summary>The whole days from the notice's sending to its date, rounded up, and at least one.</summary>
    private static int DaysLeft(CustomerNoticeContent content)
    {
        var sentAt = content.SentAt
                     ?? throw new ArgumentException($"The {content.Kind} notice needs its sending time.", nameof(content));
        var left = Utc(Date(content)) - Utc(sentAt);

        return Math.Max(1, (int)Math.Ceiling(left.TotalDays));
    }

    private static string Days(int days) => days == 1 ? "1 day" : $"{days} days";

    private static string Format(DateTime at) =>
        Utc(at).ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>A time in UTC: one of no stated kind is read as UTC, as every time Heimdall stores is.</summary>
    private static DateTime Utc(DateTime at) =>
        at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at.ToUniversalTime();
}
