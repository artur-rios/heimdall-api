using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Domain.Persistence;

/// <summary>
///     Records, once, that a customer was sent a notice (stage 2c): see <see cref="Entities.CustomerNotice" />.
/// </summary>
/// <remarks>
///     Its own seam, like <see cref="IAttemptNoticeBudgets" />: one <c>INSERT … ON CONFLICT … DO NOTHING</c> lets the
///     database decide, so of any number of instances of the billing pass recording the same notice at once, exactly
///     one takes the row and sends the email.
/// </remarks>
public interface ICustomerNotices
{
    /// <summary>
    ///     Records the notice of <paramref name="kind" /> for the cycle <paramref name="cycleKey" /> of the account.
    ///     Joins the caller's transaction when one is open, so the record and the caller's writes stand or fall
    ///     together.
    /// </summary>
    /// <returns><c>true</c> when this call recorded it, so the caller sends it; <c>false</c> when it was already recorded.</returns>
    Task<bool> TryRecordAsync(long customerAccountId, CustomerNoticeKinds kind, DateTime cycleKey, DateTime sentAt);
}
