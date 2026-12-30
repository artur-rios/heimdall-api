using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Shared.Security;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Fallback <see cref="IPasswordResetSender" /> for environments where Hermes is not configured:
///     logs the recipient and token instead of delivering a real email. Registered in place of
///     <see cref="HermesPasswordResetSender" /> when
///     <see cref="EmailDeliveryOptions.HermesConfigured" /> is false.
/// </summary>
public class LoggingPasswordResetSender(ILogger<LoggingPasswordResetSender> logger)
    : IPasswordResetSender
{
    public Task SendAsync(string email, string token, string? linkBase, EmailSender? sender)
    {
        logger.LogInformation(
            "Password reset token issued for {EmailRef}: {Token} (link base: {LinkBase})",
            LogSafeEmail.Reference(email), token, string.IsNullOrWhiteSpace(linkBase) ? "global" : "scope");

        return Task.CompletedTask;
    }
}
