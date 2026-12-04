using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Domain.Persistence;

/// <summary>
///     The waiting list's writes (FR-WL). Each that a concurrent request could race is one conditional statement
///     (NFR-27), so the row, not the caller's read, decides.
/// </summary>
public interface IWaitingList
{
    /// <summary>Inserts a new entry; <c>false</c>, without throwing, when the address is already listed.</summary>
    Task<bool> TryAddAsync(WaitingListEntry entry);

    /// <summary>
    ///     Replaces the token digest of the unconfirmed entry for <paramref name="email" /> (compared without regard
    ///     to case) and stamps <paramref name="now" /> as its last email, only when that email was sent
    ///     <paramref name="resendAfter" /> ago or more (FR-WL-03). <c>true</c> when it took.
    /// </summary>
    Task<bool> TryRenewUnconfirmedAsync(string email, string newTokenHash, DateTime now, TimeSpan resendAfter);

    /// <summary>
    ///     The same for a confirmed entry, whose confirmation it leaves as it is: its new token serves only to leave
    ///     (FR-WL-03, FR-WL-05). <c>true</c> when it took.
    /// </summary>
    Task<bool> TryRenewConfirmedAsync(string email, string newTokenHash, DateTime now, TimeSpan resendAfter);

    /// <summary>
    ///     Sets <c>ConfirmedAt</c> on the entry with this digest unless it is already set (FR-WL-04), and returns
    ///     the entry as stored; <c>null</c> when no entry has the digest.
    /// </summary>
    Task<WaitingListEntry?> ConfirmAsync(string tokenHash, DateTime now);

    /// <summary>Deletes the entry with this digest (FR-WL-05); <c>false</c> when there was none.</summary>
    Task<bool> DeleteByTokenAsync(string tokenHash);

    /// <summary>Deletes the entry with this identifier (FR-WL-07); <c>false</c> when there was none.</summary>
    Task<bool> DeleteAsync(Guid publicId);

    /// <summary>
    ///     Records that a customer invitation was sent to <paramref name="email" />'s entry, matched without regard to
    ///     case (UC-64, FR-RI-25). An address with no entry changes nothing.
    /// </summary>
    Task MarkInvitedAsync(string email, DateTime now);

    /// <summary>
    ///     Deletes <paramref name="email" />'s entry, matched without regard to case, once the address has signed up as a
    ///     customer (UC-74). An address with no entry changes nothing.
    /// </summary>
    Task DeleteByEmailAsync(string email);
}
