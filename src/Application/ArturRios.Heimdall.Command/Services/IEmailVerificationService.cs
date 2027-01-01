using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Issues, persists, and dispatches an email-verification token for a person (UC-06 /
///     FR-EV-01/02). Shared by every Create Person path so token logic is not duplicated.
/// </summary>
public interface IEmailVerificationService
{
    /// <summary>
    ///     Issues a token for <paramref name="person" />, stores it, and mails its link.
    /// </summary>
    /// <returns>
    ///     <see cref="LinkIssueResult.Sent" />, or the errors of the write that could not store the token: nothing
    ///     is mailed then (#394), and the caller answers the errors or, answering nobody, logs them.
    /// </returns>
    Task<LinkIssueResult> IssueAndSendAsync(Person person);
}
