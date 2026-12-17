using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Messaging.Email;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Delivers registration invitations through Mailgun (UC-64, FR-RI-14), choosing the link base: a scope's own
///     <c>RegistrationInvitationUrl</c>, else <see cref="EmailDeliveryOptions.RegistrationInvitationUrl" />, with the
///     code and the scope appended; for Heimdall, <see cref="EmailDeliveryOptions.AdminInvitationUrl" /> — or
///     <see cref="EmailDeliveryOptions.CustomerInvitationUrl" /> for a customer's invitation — with the code. With no base the email carries the code alone. A failure is logged by <see cref="MailgunSender" /> and
///     never propagated (AF-64j): the invitation is already stored.
/// </summary>
public class MailgunRegistrationInvitationSender(
    IEmailService emailService,
    EmailDeliveryOptions options,
    ILogger<MailgunRegistrationInvitationSender> logger)
    : MailgunSender(emailService, logger), IRegistrationInvitationSender
{
    protected override string Purpose => "registration invitation";

    public Task SendAsync(RegistrationInvitationEmail email) =>
        DeliverAsync(email.To, RegistrationInvitationText.Subject, RegistrationInvitationText.Body(email, LinkFor(email)),
            email.Sender);

    private string LinkFor(RegistrationInvitationEmail email)
    {
        if (email.ScopeId is not { } scopeId)
        {
            var heimdallBase = email.Kind == RegistrationInvitationKinds.Customer
                ? options.CustomerInvitationUrl
                : options.AdminInvitationUrl;

            return EmailDeliveryOptions.BuildLink(heimdallBase, ("code", email.Code));
        }

        var linkBase = string.IsNullOrWhiteSpace(email.ScopeLinkBase)
            ? options.RegistrationInvitationUrl
            : email.ScopeLinkBase;

        return EmailDeliveryOptions.BuildLink(linkBase, ("code", email.Code), ("scope", scopeId.ToString()));
    }
}
