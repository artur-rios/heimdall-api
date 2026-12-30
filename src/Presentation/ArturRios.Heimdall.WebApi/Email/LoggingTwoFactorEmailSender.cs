using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Shared.Security;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Fallback <see cref="ITwoFactorEmailSender" /> for environments where Hermes is not configured:
///     logs the recipient and code instead of delivering a real email. Registered in place of
///     <see cref="HermesTwoFactorEmailSender" /> when
///     <see cref="EmailDeliveryOptions.HermesConfigured" /> is false.
/// </summary>
public class LoggingTwoFactorEmailSender(ILogger<LoggingTwoFactorEmailSender> logger)
    : ITwoFactorEmailSender
{
    public Task SendAsync(string email, string code, EmailSender? sender)
    {
        logger.LogInformation("Two-factor email code issued for {EmailRef}: {Code}", LogSafeEmail.Reference(email), code);

        return Task.CompletedTask;
    }
}
