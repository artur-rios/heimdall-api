using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Issues a password reset token for a person and has it delivered (UC-12 steps 3 and 4,
///     FR-PR-02).
/// </summary>
public interface IPasswordResetService
{
    /// <summary>
    ///     Issues a token for <paramref name="person" /> and mails it, with a <c>User</c>'s scope's link and
    ///     sender, and an administrator's Heimdall's own.
    /// </summary>
    /// <returns>
    ///     <see cref="LinkIssueResult.Sent" />, or the errors of the write that could not store the token: nothing
    ///     is mailed then (#394), and the caller answers the errors or, answering nobody, logs them.
    /// </returns>
    Task<LinkIssueResult> IssueAndSendAsync(Person person);

    /// <summary>
    ///     Issues a token for <paramref name="admin" />, who owns the scope <paramref name="scopeId" />, and
    ///     mails it with that scope's sender and, while they are its only live owner, its reset link
    ///     (FR-PR-09); with a co-owner, Heimdall's own link (TH-72).
    /// </summary>
    /// <returns>As <see cref="IssueAndSendAsync" />: nothing is mailed for a token that was not stored.</returns>
    Task<LinkIssueResult> IssueAndSendForOwnedScopeAsync(Person admin, long scopeId);
}
