using System.Globalization;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     The exact wording of the registration invitation email (UC-64, FR-RI-14), kept beside the port so the
///     logging and Mailgun senders cannot drift apart.
/// </summary>
/// <remarks>
///     The scope's and the inviter's names come from records administrators control and reach another person's
///     mailbox, so each is folded onto one line (<see cref="ScopeInvitationNoticeText.OneLine" />), and neither is
///     put in the subject.
/// </remarks>
public static class RegistrationInvitationText
{
    public const string Subject = "You're invited to create an account";

    /// <summary>
    ///     The body: who invited them and to what, the link when there is one, and the code, which works only with
    ///     the invited address.
    /// </summary>
    /// <param name="email">The invitation: who sent it, what it registers, its code and when that expires.</param>
    /// <param name="link">The link carrying the code, or an empty string when no link base is configured.</param>
    public static string Body(RegistrationInvitationEmail email, string link)
    {
        var inviter = ScopeInvitationNoticeText.OneLine(email.InviterName);
        var invitation = email.Kind switch
        {
            RegistrationInvitationKinds.Customer => $"{inviter} invited you to become a Heimdall customer.",
            RegistrationInvitationKinds.SystemAdmin => $"{inviter} invited you to register as a System Admin of Heimdall.",
            _ => $"{inviter} invited you to create an account in {ScopeInvitationNoticeText.OneLine(email.TargetName)}."
        };
        var action = string.IsNullOrEmpty(link)
            ? $"To accept, register with this email address and this invitation code: {email.Code}"
            : $"To accept, open this link and register with this email address: {link}\n\nYour invitation code is {email.Code}.";

        return $"""
                {invitation}

                {action}

                The code works only with this email address, only once, and until {Format(email.ExpiresAt)}.

                If you were not expecting this invitation, ignore this email.
                """;
    }

    private static string Format(DateTime at) => at.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
