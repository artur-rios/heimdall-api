using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Shared.Security;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Development and test stand-in for <see cref="MailgunWaitingListConfirmationSender" />: logs the token instead of
///     mailing it, and the address only as a reference (NFR-22). Never registered in Production.
/// </summary>
public class LoggingWaitingListConfirmationSender(ILogger<LoggingWaitingListConfirmationSender> logger)
    : IWaitingListConfirmationSender
{
    public Task SendAsync(WaitingListConfirmationEmail email)
    {
        logger.LogInformation(
            "Waiting-list {Purpose} token issued for {EmailRef}: {Token}",
            email.Confirmed ? "leave" : "confirmation", LogSafeEmail.Reference(email.To), email.Token);

        return Task.CompletedTask;
    }
}
