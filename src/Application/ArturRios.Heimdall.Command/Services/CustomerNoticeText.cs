using System.Globalization;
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

    /// <summary>Composes the subject and the body of the notice.</summary>
    public static (string Subject, string Body) Compose(CustomerNoticeContent content, BillingOptions options)
    {
        var cause = content.Cause ?? LapseCauses.PaymentFailed;
        var grace = (int)options.GracePeriod.TotalDays;
        var deletion = (int)options.DeletionPeriod.TotalDays;
        var action = cause == LapseCauses.PaymentFailed ? "update your payment method" : "choose a plan";

        var (subject, text) = content.Kind switch
        {
            CustomerNoticeKinds.GraceStarted => GraceStarted(cause, grace, Date(content)),
            CustomerNoticeKinds.GraceSevenDaysLeft => GraceReminder(7, Date(content), action),
            CustomerNoticeKinds.GraceTwoDaysLeft => GraceReminder(2, Date(content), action),
            CustomerNoticeKinds.Suspended => (
                "Your account is suspended",
                $"Your account is suspended. Your data will be deleted on {Format(Date(content))}; pay before then to restore everything.\n\n"
                + "Until then, the apps using your scopes can't sign anyone in. You can still sign in to Heimdall to view, export and delete the people, Google users and applications in your scopes."),
            CustomerNoticeKinds.DeletionThirtyDaysLeft => DeletionReminder(30, Date(content)),
            CustomerNoticeKinds.DeletionSevenDaysLeft => DeletionReminder(7, Date(content)),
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

    private static (string Subject, string Text) GraceStarted(LapseCauses cause, int grace, DateTime endsAt)
    {
        var (subject, opening, action) = cause switch
        {
            LapseCauses.SubscriptionEnded => ("Your subscription has ended",
                $"Your subscription has ended. You have {grace} days to choose a plan.", "choose a plan"),
            LapseCauses.GrantEnded => ("Your free plan has ended",
                $"Your free plan has ended. You have {grace} days to choose a plan.", "choose a plan"),
            _ => ("Your payment didn't go through",
                $"Your payment didn't go through. You have {grace} days to update it.", "update your payment method")
        };

        return (subject,
            $"{opening}\n\nUntil {Format(endsAt)}, {GraceRestrictions} Sign in to Heimdall and open Billing to {action}.");
    }

    private static (string Subject, string Text) GraceReminder(int days, DateTime endsAt, string action) => (
        $"{days} days left to keep your scopes working",
        $"Your account has {days} days left before it is suspended, on {Format(endsAt)}. Once it is suspended, the apps using your scopes can't sign anyone in. Sign in to Heimdall and open Billing to {action}.");

    private static (string Subject, string Text) DeletionReminder(int days, DateTime dueAt) => (
        $"{days} days until your scopes are deleted",
        $"Your account is still suspended. On {Format(dueAt)}, every scope it pays for will be deleted, with everyone and everything in it. Sign in to Heimdall and open Billing to choose a plan and restore everything.");

    private static DateTime Date(CustomerNoticeContent content) =>
        content.Date ?? throw new ArgumentException($"The {content.Kind} notice needs a date.", nameof(content));

    private static string Format(DateTime at) =>
        at.ToUniversalTime().ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
}
