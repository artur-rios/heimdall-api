using System.Data.Common;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for InvitationRedemption (FR-RI-10, FR-RI-11, FR-RI-20, FR-RI-21): the claim finds an open code for
// its own target and address, charging a wrong address first and answering every failure alike; the redemption
// creates the identity and spends the code in one transaction, committed only when both took. A real race is the
// functional tests' subject (AuthControllerRegisterByInvitationTests).
public class InvitationRedemptionTests
{
    private const string Email = "invitee@test.local";
    private const long ScopeId = 7;

    private static readonly DateTime s_now = DateTime.UtcNow;

    private readonly AsyncFakeRepository<RegistrationInvitation, long> _store = new();
    private readonly InMemoryWriteTransactions _transactions = new();

    // What the database reports when the target's unique index refuses the identity's insert.
    private sealed class UniqueViolation() : DbException("duplicate key value violates unique constraint")
    {
        public override string SqlState => "23505";
    }

    // The kind a target's own codes have (FR-RI-25): what its registration paths ask for.
    private static RegistrationInvitationKinds KindFor(long? scopeId) =>
        scopeId is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser;

    private InvitationRedemption Redemption() =>
        new(new InMemoryRegistrationInvitations(_store), _transactions, InMemoryInvariantLocks.Instance);

    private async Task<(RegistrationInvitation Invitation, string Code)> SeedAsync(
        long? scopeId = ScopeId, string email = Email, DateTime? expiresAt = null, DateTime? usedAt = null,
        DateTime? revokedAt = null, int failedAttempts = 0, RegistrationInvitationKinds? kind = null)
    {
        var code = InvitationCode.New();
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scopeId,
            Kind = kind ?? KindFor(scopeId),
            Email = email,
            CodeHash = code.Hash,
            CreatedAt = s_now.AddDays(-1),
            ExpiresAt = expiresAt ?? s_now.AddDays(1),
            UsedAt = usedAt,
            RevokedAt = revokedAt,
            FailedAttempts = failedAttempts
        };
        await _store.CreateAsync(invitation);
        return (invitation, code.Display);
    }

    private static Func<IWriteTransaction, Task<(bool created, Guid? personId, Guid? googleUserId)>> Creates(
        Guid personId, List<IWriteTransaction>? seen = null) =>
        transaction =>
        {
            seen?.Add(transaction);
            return Task.FromResult<(bool, Guid?, Guid?)>((true, personId, null));
        };

    private static Task<(bool created, Guid? personId, Guid? googleUserId)> Refuses(IWriteTransaction _) =>
        Task.FromResult<(bool, Guid?, Guid?)>((false, null, null));

    [UnitFact]
    public async Task GivenAnOpenCodeForTheTargetAndAddress_WhenClaimed_ThenTheInvitationAndNothingIsWritten()
    {
        // Given
        var (invitation, code) = await SeedAsync();

        // When
        var (claimed, failure) = await Redemption().ClaimAsync(code, ScopeId, Email, s_now, KindFor(ScopeId));

        // Then
        Assert.Null(failure);
        Assert.Same(invitation, claimed);
        Assert.Null(invitation.UsedAt);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    [UnitFact]
    public async Task GivenTheCodeTypedLooselyAndTheAddressInOtherCase_WhenClaimed_ThenTheInvitationAndNoAttemptCharged()
    {
        // Given
        var (invitation, code) = await SeedAsync();

        // When — lower case, hyphens dropped, spaces around; the address in upper case
        var (claimed, failure) = await Redemption().ClaimAsync(
            $"  {code.Replace("-", "").ToLowerInvariant()} ", ScopeId, Email.ToUpperInvariant(), s_now, KindFor(ScopeId));

        // Then
        Assert.Null(failure);
        Assert.Same(invitation, claimed);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-code")]
    [InlineData("ABCD-EFGH-JKMN")]
    public async Task GivenNoCodeOrAMalformedOne_WhenClaimed_ThenInvalidCode(string? code)
    {
        // Given
        await SeedAsync();

        // When
        var (claimed, failure) = await Redemption().ClaimAsync(code, ScopeId, Email, s_now, KindFor(ScopeId));

        // Then
        Assert.Null(claimed);
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
    }

    [UnitFact]
    public async Task GivenAnUnknownCode_WhenClaimed_ThenInvalidCode()
    {
        // Given
        await SeedAsync();

        // When
        var (claimed, failure) = await Redemption().ClaimAsync(InvitationCode.New().Display, ScopeId, Email, s_now, KindFor(ScopeId));

        // Then
        Assert.Null(claimed);
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
    }

    [UnitTheory]
    [InlineData("used")]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("exhausted")]
    public async Task GivenACodeThatIsNotOpen_WhenClaimedWithItsAddress_ThenInvalidCodeAndNothingCharged(string state)
    {
        // Given
        var (invitation, code) = state switch
        {
            "used" => await SeedAsync(usedAt: s_now.AddMinutes(-1)),
            "revoked" => await SeedAsync(revokedAt: s_now.AddMinutes(-1)),
            "expired" => await SeedAsync(expiresAt: s_now.AddSeconds(-1)),
            _ => await SeedAsync(failedAttempts: RegistrationInvitation.MaxFailedAttempts)
        };
        var attempts = invitation.FailedAttempts;

        // When
        var (claimed, failure) = await Redemption().ClaimAsync(code, ScopeId, Email, s_now, KindFor(ScopeId));

        // Then
        Assert.Null(claimed);
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
        Assert.Equal(attempts, invitation.FailedAttempts);
    }

    [UnitFact]
    public async Task GivenAnotherScopesCode_WhenClaimed_ThenInvalidCodeAndNoAttemptCharged()
    {
        // Given
        var (invitation, code) = await SeedAsync(scopeId: ScopeId + 1);

        // When — even with another address, a code for another target is never charged here
        var (claimed, failure) = await Redemption().ClaimAsync(code, ScopeId, "someone-else@test.local", s_now, KindFor(ScopeId));

        // Then
        Assert.Null(claimed);
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    [UnitFact]
    public async Task GivenAHeimdallCode_WhenClaimedForAScope_ThenInvalidCode()
    {
        // Given
        var (_, code) = await SeedAsync(scopeId: null);

        // When
        var (claimed, failure) = await Redemption().ClaimAsync(code, ScopeId, Email, s_now, KindFor(ScopeId));

        // Then
        Assert.Null(claimed);
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
    }

    [UnitFact]
    public async Task GivenAScopeCode_WhenClaimedForHeimdall_ThenInvalidCode()
    {
        // Given
        var (_, code) = await SeedAsync();

        // When
        var (claimed, failure) = await Redemption().ClaimAsync(code, null, Email, s_now, KindFor(null));

        // Then
        Assert.Null(claimed);
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
    }

    [UnitFact]
    public async Task GivenTheWrongAddress_WhenClaimed_ThenInvalidCodeAndOneAttemptCharged()
    {
        // Given
        var (invitation, code) = await SeedAsync();

        // When
        var (claimed, failure) = await Redemption().ClaimAsync(code, ScopeId, "guess@test.local", s_now, KindFor(ScopeId));

        // Then
        Assert.Null(claimed);
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
        Assert.Equal(1, invitation.FailedAttempts);
        Assert.Null(invitation.UsedAt);
    }

    [UnitFact]
    public async Task GivenFiveWrongAddresses_WhenTheRightOneIsClaimed_ThenInvalidCode()
    {
        // Given
        var (invitation, code) = await SeedAsync();

        for (var i = 0; i < RegistrationInvitation.MaxFailedAttempts; i++)
        {
            await Redemption().ClaimAsync(code, ScopeId, $"guess-{i}@test.local", s_now, KindFor(ScopeId));
        }

        // When
        var (claimed, failure) = await Redemption().ClaimAsync(code, ScopeId, Email, s_now, KindFor(ScopeId));

        // Then
        Assert.Null(claimed);
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
        Assert.Equal(RegistrationInvitation.MaxFailedAttempts, invitation.FailedAttempts);
    }

    [UnitFact]
    public async Task GivenTheIdentityCreated_WhenRedeemed_ThenSpentForItInsideOneCommittedTransaction()
    {
        // Given
        var (invitation, _) = await SeedAsync();
        var personId = Guid.NewGuid();
        var seen = new List<IWriteTransaction>();

        // When
        var failure = await Redemption().RedeemAsync(invitation, Email, Creates(personId, seen), s_now);

        // Then
        Assert.Null(failure);
        Assert.Equal(s_now, invitation.UsedAt);
        Assert.Equal(personId, invitation.RegisteredPersonPublicId);
        Assert.Null(invitation.RegisteredGoogleUserPublicId);
        Assert.Single(seen);
        Assert.Equal(1, _transactions.Begun);
        Assert.Equal(1, _transactions.Committed);
    }

    [UnitFact]
    public async Task GivenAnOpenCode_WhenRedeemed_ThenTheInvitationIsLockedBeforeTheIdentityIsCreated()
    {
        // Given
        var (invitation, _) = await SeedAsync();
        var invitations = new InMemoryRegistrationInvitations(_store);
        var lockedAtCreation = new List<RegistrationInvitation>();

        // When
        var failure = await new InvitationRedemption(invitations, _transactions, InMemoryInvariantLocks.Instance).RedeemAsync(invitation, Email, _ =>
        {
            lockedAtCreation.AddRange(invitations.Locked);
            return Task.FromResult<(bool, Guid?, Guid?)>((true, Guid.NewGuid(), null));
        }, s_now);

        // Then the invitation's row was taken first: the write order puts it before an insert into its scope (#260)
        Assert.Null(failure);
        Assert.Equal([invitation], lockedAtCreation);
    }

    [UnitFact]
    public async Task GivenAScopesCode_WhenRedeemed_ThenTheScopeIsLockedBeforeTheInvitation()
    {
        // Given
        var (invitation, _) = await SeedAsync();
        var invitations = new InMemoryRegistrationInvitations(_store);
        var invitationsLockedAtScopeLock = -1;
        var scopesLockedAtCreation = 0;
        InMemoryInvariantLocks? locks = null;
        locks = new InMemoryInvariantLocks
        {
            OnLock = () =>
            {
                invitationsLockedAtScopeLock = invitations.Locked.Count;
                return Task.CompletedTask;
            }
        };

        // When
        var failure = await new InvitationRedemption(invitations, _transactions, locks).RedeemAsync(invitation, Email, _ =>
        {
            scopesLockedAtCreation = locks.ScopeLocks.Count;
            return Task.FromResult<(bool, Guid?, Guid?)>((true, Guid.NewGuid(), null));
        }, s_now);

        // Then the scope's lock was taken first, alone, and is held when the identity is created (#384): the
        // scope's deletion reads its members under that lock, and takes the scope's lock before any of its rows
        Assert.Null(failure);
        Assert.Equal([ScopeId], Assert.Single(locks.ScopeLocks));
        Assert.Equal(0, locks.SystemAdminLocks);
        Assert.Equal(0, invitationsLockedAtScopeLock);
        Assert.Equal(1, scopesLockedAtCreation);
        Assert.Equal([invitation], invitations.Locked);
    }

    [UnitFact]
    public async Task GivenAHeimdallCode_WhenRedeemed_ThenNoScopeIsLocked()
    {
        // Given a code for Heimdall itself (UC-69), which names no scope
        var (invitation, _) = await SeedAsync(scopeId: null);
        var locks = new InMemoryInvariantLocks();

        // When
        var failure = await new InvitationRedemption(new InMemoryRegistrationInvitations(_store), _transactions, locks)
            .RedeemAsync(invitation, Email, _ => Task.FromResult<(bool, Guid?, Guid?)>((true, Guid.NewGuid(), null)), s_now);

        // Then
        Assert.Null(failure);
        Assert.Empty(locks.ScopeLocks);
    }

    [UnitFact]
    public async Task GivenAGoogleUserCreated_WhenRedeemed_ThenTheInvitationRecordsTheGoogleUser()
    {
        // Given
        var (invitation, _) = await SeedAsync();
        var googleUserId = Guid.NewGuid();

        // When
        var failure = await Redemption().RedeemAsync(
            invitation, Email, _ => Task.FromResult<(bool, Guid?, Guid?)>((true, null, googleUserId)), s_now);

        // Then
        Assert.Null(failure);
        Assert.Null(invitation.RegisteredPersonPublicId);
        Assert.Equal(googleUserId, invitation.RegisteredGoogleUserPublicId);
    }

    [UnitFact]
    public async Task GivenTheIdentityNotCreated_WhenRedeemed_ThenAddressTakenAndTheCodeNotSpentOrCommitted()
    {
        // Given
        var (invitation, _) = await SeedAsync();

        // When
        var failure = await Redemption().RedeemAsync(invitation, Email, Refuses, s_now);

        // Then
        Assert.Equal(RedemptionFailures.AddressTaken, failure);
        Assert.Null(invitation.UsedAt);
        Assert.Equal(0, invitation.FailedAttempts);
        Assert.Equal(0, _transactions.Committed);
        Assert.Equal(1, _transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenAUniqueViolationCreatingTheIdentity_WhenRedeemed_ThenAddressTakenAndNothingCommitted()
    {
        // Given
        var (invitation, _) = await SeedAsync();

        // When
        var failure = await Redemption().RedeemAsync(
            invitation, Email,
            _ => throw new DbUpdateException("An error occurred while saving the entity changes.", new UniqueViolation()),
            s_now);

        // Then
        Assert.Equal(RedemptionFailures.AddressTaken, failure);
        Assert.Null(invitation.UsedAt);
        Assert.Equal(0, _transactions.Committed);
        Assert.Equal(1, _transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenAnyOtherFailureCreatingTheIdentity_WhenRedeemed_ThenItIsRethrownAndNothingCommitted()
    {
        // Given
        var (invitation, _) = await SeedAsync();

        // When / Then
        await Assert.ThrowsAsync<TimeoutException>(() => Redemption().RedeemAsync(
            invitation, Email, _ => throw new TimeoutException(), s_now));
        Assert.Null(invitation.UsedAt);
        Assert.Equal(0, _transactions.Committed);
        Assert.Equal(1, _transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenTheCodeSpentByAnotherRegistrationMeanwhile_WhenRedeemed_ThenInvalidCodeAndNothingCommitted()
    {
        // Given — a concurrent registration spends the code after this one claimed it
        var (invitation, _) = await SeedAsync();
        invitation.UsedAt = s_now.AddSeconds(-1);

        // When
        var failure = await Redemption().RedeemAsync(invitation, Email, Creates(Guid.NewGuid()), s_now);

        // Then
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
        Assert.Null(invitation.RegisteredPersonPublicId);
        Assert.Equal(0, _transactions.Committed);
        Assert.Equal(1, _transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenTheIdentityRefusedBecauseARacingRegistrationSpentTheCode_WhenRedeemed_ThenInvalidCode()
    {
        // Given — the racing registration with the same code created the identity and spent the code first, so this
        // one finds the address held; the answer is the race's (AF-68b), not a conflict
        var (invitation, _) = await SeedAsync();

        // When
        var failure = await Redemption().RedeemAsync(invitation, Email, _ =>
        {
            invitation.UsedAt = s_now;
            return Task.FromResult<(bool, Guid?, Guid?)>((false, null, null));
        }, s_now);

        // Then
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
        Assert.Equal(0, _transactions.Committed);
    }

    [UnitFact]
    public async Task GivenAnotherAddress_WhenRedeemed_ThenInvalidCodeAndNothingSpent()
    {
        // Given
        var (invitation, _) = await SeedAsync();

        // When
        var failure = await Redemption().RedeemAsync(invitation, "other@test.local", Creates(Guid.NewGuid()), s_now);

        // Then
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
        Assert.Null(invitation.UsedAt);
        Assert.Equal(0, _transactions.Committed);
    }

    // FR-RI-25: a code redeems only where its kind is expected, and one of another kind costs its invitation nothing.

    [UnitFact]
    public async Task GivenACustomerCode_WhenClaimedAsASystemAdmin_ThenInvalidCode()
    {
        // Given
        var (_, code) = await SeedAsync(scopeId: null, kind: RegistrationInvitationKinds.Customer);

        // When
        var (claimed, failure) =
            await Redemption().ClaimAsync(code, null, Email, s_now, RegistrationInvitationKinds.SystemAdmin);

        // Then
        Assert.Null(claimed);
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
    }

    [UnitFact]
    public async Task GivenACustomerCode_WhenClaimedAsACustomer_ThenTheInvitation()
    {
        // Given
        var (invitation, code) = await SeedAsync(scopeId: null, kind: RegistrationInvitationKinds.Customer);

        // When
        var (claimed, failure) =
            await Redemption().ClaimAsync(code, null, Email, s_now, RegistrationInvitationKinds.Customer);

        // Then
        Assert.Null(failure);
        Assert.Equal(invitation.PublicId, claimed!.PublicId);
    }

    [UnitFact]
    public async Task GivenACodeOfAnotherKind_WhenClaimed_ThenNoWrongAddressAttemptIsCharged()
    {
        // Given — a System Admin's code, presented as a customer's, for another address
        var (invitation, code) = await SeedAsync(scopeId: null);

        // When
        var (_, failure) = await Redemption().ClaimAsync(
            code, null, "someone-else@test.local", s_now, RegistrationInvitationKinds.Customer);

        // Then
        Assert.Equal(RedemptionFailures.InvalidCode, failure);
        Assert.Equal(0, _store.Query().Single(x => x.Id == invitation.Id).FailedAttempts);
    }
}
