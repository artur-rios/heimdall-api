namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     The exact wording of the waiting-list confirmation email (UC-70), kept beside the port so the logging and
///     Mailgun senders cannot drift apart. Nothing in it comes from the caller but the address it goes to.
/// </summary>
public static class WaitingListConfirmationText
{
    public const string Subject = "Confirm your place on Heimdall's waiting list";

    public const string ConfirmedSubject = "You're on Heimdall's waiting list";

    public static string Body(string confirmLink, string leaveLink) =>
        $"""
         Someone, hopefully you, asked to join Heimdall's waiting list with this email address.

         To confirm your place, open this link: {confirmLink}

         We'll write to you only to invite you to become a customer.

         If you didn't ask for this, ignore this email: the address is removed after seven days unless it is
         confirmed. To leave the list at any time, open this link: {leaveLink}
         """;

    /// <summary>For an address confirmed already, which someone asked to add again: nothing to confirm, a way to leave.</summary>
    public static string ConfirmedBody(string leaveLink) =>
        $"""
         Someone, hopefully you, asked to join Heimdall's waiting list with this email address. It is on the list
         already, and confirmed: there's nothing more to do, and we'll write to you only to invite you to become a
         customer.

         To leave the list, open this link: {leaveLink}

         It replaces the links in our earlier emails, which no longer work. If you didn't ask for this, ignore this
         email: you stay on the list.
         """;
}
