using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Issues the email two-factor code (FR-2F-03, FR-2F-08): retires whatever the configuration
///     still has outstanding, then generates, persists and mails a fresh 6-digit one.
/// </summary>
/// <remarks>
///     <para>
///         Three use cases need exactly this step and had a copy each — UC-36 when the Email method
///         is selected, UC-11's AF-11g when a challenge is issued, and UC-46 when the code is asked
///         for again. The copies did the same thing, which is the problem: the retirement is what
///         makes a code single-use in practice (only the newest one can ever be redeemed), so a
///         fourth caller that issued without retiring, or a copy that drifted, would quietly leave
///         two live codes for one configuration.
///     </para>
///     <para>
///         An injected service rather than a static helper like
///         <see cref="TwoFactorEmailCodeVerification" />: this one needs a mail sender as well as the
///         two repositories, and a sender is a dependency the composition root chooses (it differs
///         between environments), not a parameter every call site should have to thread through.
///     </para>
/// </remarks>
public interface ITwoFactorEmailCodeIssuer
{
    /// <summary>
    ///     Retires the configuration's outstanding codes and issues a fresh one, mailed to
    ///     <paramref name="email" />.
    /// </summary>
    /// <param name="twoFactorAuth">The configuration the code belongs to.</param>
    /// <param name="email">The address to mail it to — the person's own, never one a caller supplied.</param>
    /// <param name="cancellationToken">The request's, for the lookup of the scope's sender.</param>
    /// <returns>
    ///     <see langword="null" /> on success, or the persistence errors that stopped it. On errors
    ///     nothing was retired, stored or mailed (#403): the retirement and the new code are one
    ///     transaction, so the code the person holds is still the live one. A caller that answers
    ///     somebody returns the errors, which <c>DataAccessMessageMap</c> gives their status; one that
    ///     does not (UC-46) logs them, since nothing else will. Delivery
    ///     failures are not reported: the code is persisted before it is sent, and no use case
    ///     defines a flow in which a caller is told the mail did not go out — that is precisely what
    ///     UC-46 exists to let them retry.
    /// </returns>
    /// <remarks>
    ///     Opens a transaction of its own, so the caller must not hold one (<c>IWriteTransactions</c>).
    /// </remarks>
    Task<IEnumerable<string>?> ReissueAsync(TwoFactorAuth twoFactorAuth, string email,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     <see cref="ReissueAsync(TwoFactorAuth, string, CancellationToken)" />, for a caller that must know,
    ///     when the reissue fails, whether its code was handed to the sender by then: UC-36 gives the send it
    ///     reserved back only when it was not (FR-PE-16, #414, #420).
    /// </summary>
    /// <param name="twoFactorAuth">The configuration the code belongs to.</param>
    /// <param name="email">The address to mail it to — the person's own, never one a caller supplied.</param>
    /// <param name="handingOver">
    ///     Called once, when the new code is stored and the scope's sender read, just before the code is handed
    ///     to the sender. Errors returned, or an exception thrown, without it having been called mean that
    ///     nothing was mailed: no code was stored as far as the request can tell (a commit that fails for a
    ///     temporary reason may have been applied, #413), or one was and the read of the scope's sender failed
    ///     (#420). An exception thrown after it comes from the sender, which may have mailed the code.
    /// </param>
    /// <param name="cancellationToken">The request's, for the lookup of the scope's sender.</param>
    /// <returns>As the other overload.</returns>
    Task<IEnumerable<string>?> ReissueAsync(TwoFactorAuth twoFactorAuth, string email, Action handingOver,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Marks every not-yet-used, not-yet-expired code for the configuration as used, without
    ///     issuing a replacement — what UC-36 does when the Email method is deselected and the
    ///     outstanding code should simply stop working.
    /// </summary>
    /// <returns><see langword="null" /> on success, or the persistence errors that stopped it.</returns>
    Task<IEnumerable<string>?> RetireOutstandingAsync(long twoFactorAuthId);
}
