using ArturRios.Billing;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Messaging.Email;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Sends a customer notice through Mailgun, and reports whether it was accepted.
/// </summary>
/// <remarks>
///     Deliberately does not extend <see cref="MailgunSender" />, for the reason
///     <see cref="MailgunRestrictionLiftNotifier" /> does not: the caller must know whether the notice went out.
/// </remarks>
public class MailgunCustomerNoticeSender(
    IEmailService emailService,
    BillingOptions billingOptions,
    ILogger<MailgunCustomerNoticeSender> logger) : ICustomerNoticeSender
{
    public async Task<bool> SendAsync(string email, CustomerNoticeContent content)
    {
        var (subject, body) = CustomerNoticeText.Compose(content, billingOptions);

        try
        {
            var result = await emailService.SendEmailAsync(email, subject, body);

            if (!result.Success)
            {
                logger.LogError(
                    "Hermes refused the {Kind} customer notice for {EmailRef}: {Errors}",
                    content.Kind, LogSafeEmail.Reference(email), string.Join(" | ", result.Errors));
            }

            return result.Success;
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception, "Could not deliver the {Kind} customer notice to {EmailRef}",
                content.Kind, LogSafeEmail.Reference(email));

            return false;
        }
    }
}
