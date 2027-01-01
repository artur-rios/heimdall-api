using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Issues, persists, and dispatches an email-verification token for a person (UC-06 /
///     FR-EV-01/02). Shared by every Create Person path so token logic is not duplicated, and by the two
///     requests that send a person's link again (UC-15, UC-51), for which it also retires the links the new
///     one replaces.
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

    /// <summary>
    ///     Replaces the links <paramref name="person" /> holds (UC-15 steps 3 to 5, UC-51 step 5; FR-EV-04,
    ///     FR-EV-06): retires every live one, stores a new token, and mails its link.
    /// </summary>
    /// <returns>
    ///     <see cref="LinkIssueResult.Sent" />, or the errors of the write that stopped it. On errors nothing was
    ///     retired, stored or mailed (#405): the retirement and the new token are one transaction, so the links
    ///     the person holds are still the live ones. The caller answers the errors, which
    ///     <c>DataAccessMessageMap</c> gives their status. The link is mailed only once that transaction is
    ///     committed.
    /// </returns>
    /// <remarks>
    ///     Opens a transaction of its own, so the caller must not hold one (<c>IWriteTransactions</c>).
    /// </remarks>
    Task<LinkIssueResult> ReissueAndSendAsync(Person person);
}
