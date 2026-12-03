namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>The waiting list's messages (UC-70 to UC-73, FR-WL).</summary>
public static class WaitingListMessages
{
    public const string JoinAccepted = "Thanks. If the address is new, a confirmation email is on its way.";
    public const string EmailInvalid = "Enter a valid email address.";
    public const string WaitingListClosed = "The waiting list isn't open.";
    public const string Confirmed = "Your place on the waiting list is confirmed.";
    public const string Left = "You've left the waiting list.";
    public const string InvalidLink = "This link isn't valid.";
    public const string EntryRemoved = "The entry was removed.";
    public const string EntryNotFound = "Waiting-list entry not found.";
}
