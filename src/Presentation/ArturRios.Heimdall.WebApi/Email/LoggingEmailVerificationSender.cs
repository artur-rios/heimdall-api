using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Shared.Security;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Fallback <see cref="IEmailVerificationSender" /> for environments where Hermes is not configured
///     credentials: logs the recipient and token instead of delivering a real email. Registered in
///     place of <see cref="HermesEmailVerificationSender" /> when
///     <see cref="EmailDeliveryOptions.HermesConfigured" /> is false — which is how the functional
///     suite stays off the network.
/// </summary>
public class LoggingEmailVerificationSender(ILogger<LoggingEmailVerificationSender> logger)
    : IEmailVerificationSender
{
    public Task SendAsync(string email, string token, string? linkBase, EmailSender? sender)
    {
        logger.LogInformation(
            "Email verification token issued for {EmailRef}: {Token} (link base: {LinkBase})",
            LogSafeEmail.Reference(email), token, string.IsNullOrWhiteSpace(linkBase) ? "global" : "scope");

        return Task.CompletedTask;
    }
}
