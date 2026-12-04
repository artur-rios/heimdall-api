namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     The email of UC-70: the token for the confirm and leave links, built by the sender. For an address
///     <paramref name="Confirmed" /> already, only the leave link (FR-WL-03).
/// </summary>
public sealed record WaitingListConfirmationEmail(string To, string Token, bool Confirmed = false);

public interface IWaitingListConfirmationSender
{
    /// <summary>Sends the email. A delivery failure is logged, never thrown (FR-WL-02).</summary>
    Task SendAsync(WaitingListConfirmationEmail email);
}
