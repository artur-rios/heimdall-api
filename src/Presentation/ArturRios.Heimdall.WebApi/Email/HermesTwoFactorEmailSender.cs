using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Messaging.Email;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Delivers UC-36's two-factor email code as a real email through Hermes (FR-2F-03). Registered
///     in place of <see cref="LoggingTwoFactorEmailSender" /> whenever Hermes is configured.
/// </summary>
public class HermesTwoFactorEmailSender(
    IEmailService emailService,
    ILogger<HermesTwoFactorEmailSender> logger)
    : HermesSender(emailService, logger), ITwoFactorEmailSender
{
    private const string Subject = "Your two-factor authentication code";

    protected override string Purpose => "two-factor authentication code";

    public Task SendAsync(string email, string code, EmailSender? sender)
    {
        var body = $"""
                    Your two-factor authentication code is: {code}

                    This code expires in 10 minutes. If you didn't request this, you can ignore this
                    email — nothing has changed.
                    """;

        return DeliverAsync(email, Subject, body, sender);
    }
}
