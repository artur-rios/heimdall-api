using ArturRios.Heimdall.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     The verification link of a person just created (UC-06's last step before the answer, FR-EV-01/02), for
///     the three paths that create one.
/// </summary>
/// <remarks>
///     The person is stored by the time their link is issued, and stands whatever becomes of it. A link whose
///     token could not be stored is not mailed (<see cref="LinkIssueResult" />, #394), as one that could not be
///     delivered does not arrive, and the creation is answered as created either way: the person asks for the
///     link again (UC-15), or an administrator does (UC-51). Nobody is answered the failure, so it is logged
///     here, as a delivery failure is by the sender.
/// </remarks>
public static class NewPersonVerificationLink
{
    public static async Task IssueAsync(IEmailVerificationService emailVerification, Person person, ILogger logger)
    {
        var link = await emailVerification.IssueAndSendAsync(person);

        if (link.Failed)
        {
            // Neither the address nor the person in the log (NFR-22): the errors are the repository's fixed texts.
            logger.LogError(
                "A new person's verification link was not sent: its token could not be stored: {Errors}",
                string.Join(" | ", link.Errors));
        }
    }
}
