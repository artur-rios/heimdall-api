using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Security;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>Why a registration invitation code was not redeemed (FR-RI-20, FR-RI-21).</summary>
public enum RedemptionFailures
{
    /// <summary>
    ///     Every failure of the code, one answer for all (FR-RI-20): missing, malformed, unknown, not open,
    ///     another target's, another address's (charged first, FR-RI-11), or spent by a concurrent registration.
    /// </summary>
    InvalidCode,

    /// <summary>The address is already held in the target, so no identity was created and the code was not spent.</summary>
    AddressTaken
}

/// <summary>
///     Redeems a registration invitation code (FR-RI-10, FR-RI-11, FR-RI-21) for whichever identity a registration
///     creates: a password <c>User</c> (UC-68), a <c>SystemAdmin</c> (UC-69), a customer (UC-74) or a Google User (UC-25). The caller
///     checks the target's mode; this checks the code, and spends it with the identity's creation.
/// </summary>
public interface IInvitationRedemption
{
    /// <summary>
    ///     Finds the open invitation <paramref name="code" /> names for the target <paramref name="scopeId" />
    ///     (<c>null</c> for Heimdall) and <paramref name="email" />. A code that is malformed, unknown, not open at
    ///     <paramref name="now" /> or another target's is <see cref="RedemptionFailures.InvalidCode" />; one for
    ///     another address (compared case-insensitively) is charged a wrong-address attempt first, then is
    ///     <see cref="RedemptionFailures.InvalidCode" /> too. A code of another <paramref name="kind" /> than the
    ///     registration's is <see cref="RedemptionFailures.InvalidCode" /> before its address is compared, so it is
    ///     never charged (FR-RI-25). Nothing is spent.
    /// </summary>
    Task<(RegistrationInvitation? invitation, RedemptionFailures? failure)> ClaimAsync(
        string? code, long? scopeId, string email, DateTime now, RegistrationInvitationKinds kind);

    /// <summary>
    ///     In one transaction: locks the scope <paramref name="invitation" /> is for, if it is for one, then the
    ///     invitation, runs <paramref name="createIdentity" />, then spends the invitation for the identity it
    ///     reports, committing only when both took. <c>null</c> when they did; otherwise nothing is kept. The
    ///     invitation's row is locked before the identity is inserted because that is the order every write takes
    ///     them in (<see cref="IScopeCascades" />, #260): a hard delete of the scope removes its invitations before
    ///     its own row, which the insert's foreign key holds. The scope's lock (<see cref="IInvariantLocks" />)
    ///     comes before both, as that delete takes it (#384): the identity is then created wholly before a
    ///     deletion of the scope, which finds it among the scope's members, or wholly after it.
    /// </summary>
    /// <param name="invitation">An invitation <see cref="ClaimAsync" /> returned.</param>
    /// <param name="email">The address registered; the spend takes only if it is the invitation's.</param>
    /// <param name="createIdentity">
    ///     Writes the identity inside the transaction it is handed, unless the address is held in the target:
    ///     <c>created</c> is <c>false</c> then, or the write may fail on a unique index. The identity's public id
    ///     is recorded on the invitation. It runs under the scope's lock, so it is where a caller reads the scope
    ///     again (<see cref="LockedScope.IsLiveAsync" />) and refuses one deleted since the request read it, as
    ///     UC-68 and UC-25 do (#384, #391).
    /// </param>
    /// <param name="now">The moment the code must still be open at.</param>
    Task<RedemptionFailures?> RedeemAsync(
        RegistrationInvitation invitation, string email,
        Func<IWriteTransaction, Task<(bool created, Guid? personId, Guid? googleUserId)>> createIdentity,
        DateTime now);
}

/// <remarks>
///     <para>
///         <b>A code is spent at most once</b> (NFR-27). The spend is <see cref="IRegistrationInvitations.TrySpendAsync" />,
///         one conditional write that takes only while the invitation is open and names this address, in the
///         transaction that created the identity: a spend that touches no row rolls the identity back.
///     </para>
///     <para>
///         <b>Two registrations racing one code.</b> Both pass the claim and both try to create an identity with the
///         same address. The second's insert waits on the first's in the target's unique index and, once the first
///         commits, fails on it, or finds the address held if it looks after that commit. Either way the second is
///         refused for the address — but the address is held by the identity the code itself just created, which a
///         caller must hear about as the code it presented having been spent (AF-68b), not as a conflict. So a refusal
///         for the address re-reads the invitation once the transaction is rolled back, and answers
///         <see cref="RedemptionFailures.InvalidCode" /> when it is no longer open.
///     </para>
///     <para>
///         A wrong address is charged before it is answered (FR-RI-11): the charge is a conditional write on the
///         invitation being open, so of racing guesses no more than the budget's five are ever charged, and the fifth
///         exhausts it. The charge is made whatever its outcome, so a guess answers alike whether or not it was the
///         one that exhausted the invitation.
///     </para>
/// </remarks>
public class InvitationRedemption(
    IRegistrationInvitations invitations, IWriteTransactions transactions, IInvariantLocks locks)
    : IInvitationRedemption
{
    public async Task<(RegistrationInvitation? invitation, RedemptionFailures? failure)> ClaimAsync(
        string? code, long? scopeId, string email, DateTime now, RegistrationInvitationKinds kind)
    {
        // FR-RI-09: anything that is not a code never reaches the database.
        var hash = InvitationCode.HashOf(code);

        if (hash is null)
        {
            return (null, RedemptionFailures.InvalidCode);
        }

        var invitation = await invitations.FindByHashAsync(hash);

        // A code for another target, or of another kind, is refused before the address is compared, and so is never
        // charged: its address is a question for its own target and kind alone. A customer's code never makes a
        // System Admin (FR-RI-25).
        if (invitation is null || !IsOpen(invitation, now) || invitation.ScopeId != scopeId || invitation.Kind != kind)
        {
            return (null, RedemptionFailures.InvalidCode);
        }

        if (!SameAddress(invitation.Email, email))
        {
            await invitations.TryChargeWrongAddressAsync(invitation, now);

            return (null, RedemptionFailures.InvalidCode);
        }

        return (invitation, null);
    }

    public async Task<RedemptionFailures?> RedeemAsync(
        RegistrationInvitation invitation, string email,
        Func<IWriteTransaction, Task<(bool created, Guid? personId, Guid? googleUserId)>> createIdentity,
        DateTime now)
    {
        var failure = await CreateAndSpendAsync(invitation, email, createIdentity, now);

        // The transaction is rolled back by now, so this reads what the racing registration committed.
        if (failure == RedemptionFailures.AddressTaken && !await StillOpenAsync(invitation, now))
        {
            return RedemptionFailures.InvalidCode;
        }

        return failure;
    }

    private async Task<RedemptionFailures?> CreateAndSpendAsync(
        RegistrationInvitation invitation, string email,
        Func<IWriteTransaction, Task<(bool created, Guid? personId, Guid? googleUserId)>> createIdentity,
        DateTime now)
    {
        // Every return before the commit rolls back, and so does an exception, which is left to the caller.
        await using var transaction = await transactions.BeginAsync();

        // The scope's lock before any row (#384), the place IInvariantLocks gives it: a deletion of the scope
        // (UC-04, UC-05) holds it while it marks or removes the members it found, so the identity is created
        // before the deletion looks or after it has committed, never beside it. Heimdall's own invitations
        // (UC-69, UC-74) name no scope.
        if (invitation.ScopeId is { } scopeId)
        {
            await locks.LockAsync([scopeId]);
        }

        // Then the invitation's row (#260): the identity's insert takes a key-share lock on the scope, and the write
        // order (IScopeCascades) puts the invitation before it, as a hard delete of the scope takes them.
        await invitations.LockAsync(invitation);

        (bool created, Guid? personId, Guid? googleUserId) identity;

        try
        {
            identity = await createIdentity(transaction);
        }
        catch (Exception exception) when (RelationalErrors.IsUniqueViolation(exception))
        {
            return RedemptionFailures.AddressTaken;
        }

        if (!identity.created)
        {
            return RedemptionFailures.AddressTaken;
        }

        if (!await invitations.TrySpendAsync(invitation, email, now, identity.personId, identity.googleUserId))
        {
            return RedemptionFailures.InvalidCode;
        }

        await transaction.CommitAsync();

        return null;
    }

    private async Task<bool> StillOpenAsync(RegistrationInvitation invitation, DateTime now)
    {
        var current = await invitations.FindByHashAsync(invitation.CodeHash);

        return current is not null && IsOpen(current, now);
    }

    /// <summary><see cref="RegistrationInvitation.OpenAt" />'s question, asked of a row already read.</summary>
    private static bool IsOpen(RegistrationInvitation invitation, DateTime now) =>
        invitation.StatusAt(now) == RegistrationInvitationStatuses.Pending;

    /// <summary>Case-insensitively, as the spend compares them in SQL (<c>lower(email)</c>).</summary>
    private static bool SameAddress(string invited, string given) =>
        string.Equals(invited.ToLowerInvariant(), given.Trim().ToLowerInvariant(), StringComparison.Ordinal);
}
