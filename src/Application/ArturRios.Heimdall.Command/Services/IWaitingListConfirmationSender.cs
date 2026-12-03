namespace ArturRios.Heimdall.Command.Services;

/// <summary>The confirmation email of UC-70: the token for the confirm and leave links, built by the sender.</summary>
public sealed record WaitingListConfirmationEmail(string To, string Token);

public interface IWaitingListConfirmationSender
{
    /// <summary>Sends the email. A delivery failure is logged, never thrown (FR-WL-02).</summary>
    Task SendAsync(WaitingListConfirmationEmail email);
}
