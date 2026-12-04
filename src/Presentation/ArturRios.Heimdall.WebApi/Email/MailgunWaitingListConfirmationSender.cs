using ArturRios.Heimdall.Command.Services;
using ArturRios.Messaging.Email;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Mails UC-70's confirmation: a link to confirm and one to leave, both <c>HEIMDALL_WAITING_LIST_URL</c> with the
///     token (<c>&lt;base&gt;/confirm?token=</c>, <c>&lt;base&gt;/leave?token=</c>); to a confirmed address, only the
///     leave link.
/// </summary>
public class MailgunWaitingListConfirmationSender(
    IEmailService emailService,
    EmailDeliveryOptions options,
    ILogger<MailgunWaitingListConfirmationSender> logger)
    : MailgunSender(emailService, logger), IWaitingListConfirmationSender
{
    protected override string Purpose => "waiting-list confirmation";

    public Task SendAsync(WaitingListConfirmationEmail email)
    {
        var linkBase = options.WaitingListUrl.TrimEnd('/');
        var leaveLink = EmailDeliveryOptions.BuildLink($"{linkBase}/leave", email.Token);

        return email.Confirmed
            ? DeliverAsync(email.To, WaitingListConfirmationText.ConfirmedSubject,
                WaitingListConfirmationText.ConfirmedBody(leaveLink))
            : DeliverAsync(email.To, WaitingListConfirmationText.Subject, WaitingListConfirmationText.Body(
                EmailDeliveryOptions.BuildLink($"{linkBase}/confirm", email.Token), leaveLink));
    }
}
