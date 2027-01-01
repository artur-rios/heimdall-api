using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Domain.Persistence;

/// <summary>
///     The writes of registration invitations (FR-RI-08, FR-RI-10, FR-RI-11, FR-RI-17). Opening one revokes the
///     address's earlier code in the same transaction, and every write that ends or charges an invitation is
///     one conditional <c>UPDATE … WHERE</c> on <see cref="RegistrationInvitation.OpenAt" />, as
///     <see cref="IScopeOwnerInvitations" />' are, so of any number of racing writes on one invitation only
///     those its state still allows take effect (NFR-27).
/// </summary>
public interface IRegistrationInvitations
{
    /// <summary>
    ///     In one transaction: revokes, at <paramref name="now" />, every unused and unrevoked invitation of the
    ///     same target (<paramref name="scopeId" />, <c>null</c> for Heimdall) and lower-cased address, then
    ///     inserts the new one, so the address never holds two working codes (FR-RI-08). One that had already
    ///     expired or been exhausted keeps listing as such. When a simultaneous open of the same address wins the
    ///     partial unique index, the whole step is retried once, revoking that one in turn.
    /// </summary>
    /// <param name="scopeId">The scope the invitation is to, or <c>null</c> for Heimdall.</param>
    /// <param name="email">The address, trimmed; stored as given.</param>
    /// <param name="codeHash">The digest of the code (FR-RI-09); the code itself is never stored.</param>
    /// <param name="invitedByPersonId">
    ///     The person who sent it, or <c>null</c>; never with <paramref name="invitedByApplicationId" />.
    /// </param>
    /// <param name="now">When the invitation is opened, and the earlier ones revoked.</param>
    /// <param name="expiresAt">When the code stops working.</param>
    /// <param name="kind">What the code registers (FR-RI-25): <c>ScopeUser</c> exactly when a scope is the target.</param>
    /// <param name="complimentaryPlanId">A <c>Customer</c> invitation's free plan, or <c>null</c>.</param>
    /// <param name="complimentaryUntil">When that free plan ends, or <c>null</c>.</param>
    /// <param name="invitedByApplicationId">
    ///     The application that sent it with its own token (FR-RI-26), or <c>null</c>; never with
    ///     <paramref name="invitedByPersonId" />.
    /// </param>
    /// <param name="delivery">How its code reaches the invitee (FR-RI-27).</param>
    Task<RegistrationInvitation> OpenAsync(
        long? scopeId, string email, string codeHash, long? invitedByPersonId, DateTime now, DateTime expiresAt,
        RegistrationInvitationKinds kind, long? complimentaryPlanId = null, DateTime? complimentaryUntil = null,
        long? invitedByApplicationId = null,
        RegistrationInvitationDeliveries delivery = RegistrationInvitationDeliveries.Email);

    /// <summary>The invitation stored under <paramref name="codeHash" />, open or not; <c>null</c> when none is.</summary>
    Task<RegistrationInvitation?> FindByHashAsync(string codeHash);

    /// <summary>
    ///     Revokes the invitation at <paramref name="now" /> if it is still open then (FR-RI-17). <c>false</c>
    ///     means it was not, and nothing was written.
    /// </summary>
    Task<bool> TryRevokeAsync(RegistrationInvitation invitation, DateTime now);

    /// <summary>
    ///     Charges the invitation one wrong-address attempt if it is still open at <paramref name="now" />
    ///     (FR-RI-11); the fifth charge exhausts it. <c>false</c> means it was not open, and nothing was
    ///     written.
    /// </summary>
    Task<bool> TryChargeWrongAddressAsync(RegistrationInvitation invitation, DateTime now);

    /// <summary>
    ///     Takes the invitation's row lock (<c>SELECT … FOR NO KEY UPDATE</c>) for the caller's
    ///     <see cref="IWriteTransaction" />, before the identity its code registers is inserted. The write order
    ///     (<see cref="IScopeCascades" />, #260) puts an invitation before any insert into its scope, and
    ///     <see cref="TrySpendAsync" /> comes after that insert: without this, a redemption holding the scope's
    ///     key-share lock and a hard delete of the scope holding the invitation wait on each other. With it, one of
    ///     them waits here, holding nothing the other asks for next.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     No transaction is open: the lock would end with the statement.
    /// </exception>
    Task LockAsync(RegistrationInvitation invitation);

    /// <summary>
    ///     Spends the code (FR-RI-10): marks the invitation used, recording the identity it created, only while
    ///     it is open at <paramref name="now" /> and <paramref name="email" /> is the address it was sent to,
    ///     compared case-insensitively. <c>false</c> means nothing was written.
    /// </summary>
    /// <remarks>
    ///     Call it inside the caller's <see cref="IWriteTransaction" />, beside the write that creates the
    ///     identity, so a refused spend rolls that write back, and after <see cref="LockAsync" />, taken before
    ///     that write.
    /// </remarks>
    Task<bool> TrySpendAsync(
        RegistrationInvitation invitation, string email, DateTime now, Guid? personPublicId, Guid? googleUserPublicId);

    /// <summary>
    ///     Anonymisation (NFR-20), in one transaction: clears <paramref name="personIds" /> as the sender of every
    ///     invitation, and deletes the invitations that registered any of them. A sent invitation stands: it is the
    ///     target's, not the sender's. A used one holds the registrant's address beside their public id, so keeping
    ///     it would name the erased person again until the purge. The invitations of both statements are locked
    ///     first, in ascending id order (<see cref="IScopeCascades" />): a hard delete of a scope, a person or an
    ///     application takes several of the same rows.
    /// </summary>
    Task ForgetPersonsAsync(IReadOnlyCollection<long> personIds);

    /// <summary>
    ///     Anonymisation (NFR-20): deletes the invitations that registered any of <paramref name="googleUserIds" />,
    ///     for the reason <see cref="ForgetPersonsAsync" /> deletes a person's, and as it does: in a transaction of
    ///     its own that first locks them in ascending id order.
    /// </summary>
    Task ForgetGoogleUsersAsync(IReadOnlyCollection<long> googleUserIds);
}
