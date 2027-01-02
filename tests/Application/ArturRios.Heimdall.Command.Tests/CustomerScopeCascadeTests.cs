using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for CustomerScopeCascade's lock checks: the cascade writes only the scopes the caller locked and the
// accounts the guard (SubscriptionBlocksUnderLockAsync) locked. A scope or account that came into the deletion after
// those locks — an ownership gained since, which nothing locks — is written neither unlocked nor locked out of the
// ascending order: nothing is written, and the cascade answers the data store's "temporarily unavailable" error, which
// a request's handler returns (503, NFR-33, #402) and a pass throws. It was an exception, and a request's 500. What
// still throws is a caller that took no locks at all, which no retry mends. The locks themselves, and the cascade's
// writes, are the functional suite's (CustomerScopeCascadeTests and HolderDeletionRaceTests in WebApi.Tests).
//
// And for what it does with a repository write that fails: it stops there and hands the write's errors back, so a
// request's handler answers them as it answers a failed write of its own, where it once threw them as an exception of
// their text alone, which a request was answered 500 for. Through HTTP and against PostgreSQL that is
// DeadlockVictimTests' and CustomerScopeCascadeFailureTests'.
public class CustomerScopeCascadeTests
{
    private const long PersonId = 1;

    private sealed class Fakes
    {
        public AsyncFakeRepository<Scope, long> Scopes { get; } = new();
        public AsyncFakeRepository<Person, long> Persons { get; } = new();
        public AsyncFakeRepository<GoogleUser, long> GoogleUsers { get; } = new();
        public AsyncFakeRepository<Application, long> Applications { get; } = new();
        public AsyncFakeRepository<CustomerAccount, long> Accounts { get; } = new();
        public InMemoryInvariantLocks Locks { get; } = new();

        /// <param name="scopeWriter">What scopes are written through; the fake itself by default.</param>
        /// <param name="accountWriter">What accounts are written through; the fake itself by default.</param>
        public CustomerScopeCascade Cascade(
            IAsyncRepository<Scope, long>? scopeWriter = null,
            IAsyncRepository<CustomerAccount, long>? accountWriter = null) => new(
            new DeletionImpactReader(Scopes, Persons, new BillingOptions(), new NullBillingProvider()),
            Scopes, scopeWriter ?? Scopes, Persons, GoogleUsers, Applications, Accounts, accountWriter ?? Accounts,
            new InMemoryAtomicWrites(), new InMemoryScopeCascades(Persons, GoogleUsers, Applications),
            new InMemoryErasedSubjects(), Locks);

        /// <summary>The holder, with their own account.</summary>
        public async Task<(Person Holder, CustomerAccount Own)> HolderAsync()
        {
            var holder = new Person { Id = PersonId, PublicId = Guid.NewGuid(), RoleId = (long)Roles.ScopeAdmin };
            await Persons.CreateAsync(holder);
            var own = new CustomerAccount
            {
                PublicId = Guid.NewGuid(),
                PersonId = holder.Id,
                Person = holder,
                Status = CustomerAccountStatuses.Active
            };
            await Accounts.CreateAsync(own);
            return (holder, own);
        }

        /// <summary>A scope billed to <paramref name="account" /> that <paramref name="owner" /> alone owns.</summary>
        public async Task<Scope> SoleScopeAsync(Person owner, CustomerAccount account)
        {
            var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"s{Guid.NewGuid():N}", CustomerAccountId = account.Id };
            await Scopes.CreateAsync(scope);
            var ownership = new ScopeOwner { ScopeId = scope.Id, PersonId = owner.Id, Scope = scope, Person = owner };
            scope.Owners.Add(ownership);
            owner.ScopeOwnerships.Add(ownership);
            return scope;
        }
    }

    [UnitFact]
    public async Task GivenAScopeOwnedSinceTheScopeLocks_WhenSuspended_ThenItIsAnsweredAsTemporaryAndNothingIsWritten()
    {
        // Given — the caller locked the holder's scopes while they owned none, then they gained a billed one
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var cascade = fakes.Cascade();
        await fakes.Locks.LockAsync([], systemAdmins: true);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: false));
        var gained = await fakes.SoleScopeAsync(holder, own);

        // When
        var suspension = await cascade.SuspendAsync(PersonId, DateTime.UtcNow);

        // Then — a race, since the locks were taken: answered as a retryable failure, and what was found is kept
        // for a pass's log alone
        Assert.Equal([RelationalErrors.TransientMessage], suspension.Errors);
        Assert.Contains($"scopes [{gained.Id}]", suspension.Race);
        Assert.Equal([MetAfterTheLocks("a scope")], Explained(suspension));
        Assert.False(gained.IsDeleted);
        Assert.Equal(CustomerAccountStatuses.Active, own.Status);
    }

    [UnitFact]
    public async Task GivenAnAccountOpenedSinceTheGuard_WhenSuspended_ThenItIsAnsweredAsTemporaryAndNothingIsWritten()
    {
        // Given — the guard ran while the person held no account, and locked none; then one was opened for them
        var fakes = new Fakes();
        var holder = new Person { Id = PersonId, PublicId = Guid.NewGuid(), RoleId = (long)Roles.ScopeAdmin };
        await fakes.Persons.CreateAsync(holder);
        var cascade = fakes.Cascade();
        await fakes.Locks.LockAsync([], systemAdmins: true);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: false));
        var opened = new CustomerAccount
        {
            PublicId = Guid.NewGuid(),
            PersonId = holder.Id,
            Person = holder,
            Status = CustomerAccountStatuses.Active
        };
        await fakes.Accounts.CreateAsync(opened);

        // When
        var suspension = await cascade.SuspendAsync(PersonId, DateTime.UtcNow);

        // Then
        Assert.Equal([RelationalErrors.TransientMessage], suspension.Errors);
        Assert.Contains($"customer accounts [{opened.Id}]", suspension.Race);
        Assert.Equal([MetAfterTheLocks("a customer account")], Explained(suspension));
        Assert.Equal(CustomerAccountStatuses.Active, opened.Status);
        Assert.Empty(fakes.Locks.AccountLocks);
    }

    // A caller that took no locks is a mistake in the code, not a race: sent again, it would fail the same way. It
    // is still thrown, so a request is answered 500 and the mistake is seen.

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenACallerThatTookNoScopeLocks_WhenTheCascadeWrites_ThenItThrowsAndNothingIsWritten(bool permanent)
    {
        // Given — the guard ran, but the caller never locked the holder's scopes
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var scope = await fakes.SoleScopeAsync(holder, own);
        var cascade = fakes.Cascade();
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent));

        // When
        Func<Task> write = permanent
            ? () => cascade.FinishAsync(PersonId, DateTime.UtcNow)
            : () => cascade.SuspendAsync(PersonId, DateTime.UtcNow);

        // Then
        var mistake = await Assert.ThrowsAsync<InvalidOperationException>(write);
        Assert.Contains("never took their locks", mistake.Message);
        Assert.False(scope.IsDeleted);
        Assert.NotNull(fakes.Scopes.Query().SingleOrDefault(x => x.Id == scope.Id));
        Assert.Equal(CustomerAccountStatuses.Active, own.Status);
        Assert.Equal(holder.Id, own.PersonId);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenACallerThatNeverRanTheGuard_WhenTheCascadeWrites_ThenItThrowsAndNothingIsWritten(bool permanent)
    {
        // Given — the caller locked the holder's scopes, and never ran the guard that locks the accounts
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var scope = await fakes.SoleScopeAsync(holder, own);
        var cascade = fakes.Cascade();
        await fakes.Locks.LockAsync([scope.Id], systemAdmins: true);

        // When
        Func<Task> write = permanent
            ? () => cascade.FinishAsync(PersonId, DateTime.UtcNow)
            : () => cascade.SuspendAsync(PersonId, DateTime.UtcNow);

        // Then
        var mistake = await Assert.ThrowsAsync<InvalidOperationException>(write);
        Assert.Contains("never took their locks", mistake.Message);
        Assert.False(scope.IsDeleted);
        Assert.NotNull(fakes.Scopes.Query().SingleOrDefault(x => x.Id == scope.Id));
        Assert.Equal(CustomerAccountStatuses.Active, own.Status);
        Assert.Equal(holder.Id, own.PersonId);
    }

    [UnitFact]
    public async Task GivenAnAccountLockedOnItsOwn_WhenSuspended_ThenTheGuardStillNeverRanAndItThrows()
    {
        // Given — a lock of one account is no guard: it says nothing of the others the deletion may come to write
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var other = new CustomerAccount { PublicId = Guid.NewGuid(), Status = CustomerAccountStatuses.NoPlan };
        await fakes.Accounts.CreateAsync(other);
        await fakes.Locks.LockAsync([], systemAdmins: true);
        await fakes.Locks.LockCustomerAccountAsync(other.Id);

        // When
        var suspension = () => fakes.Cascade().SuspendAsync(PersonId, DateTime.UtcNow);

        // Then
        await Assert.ThrowsAsync<InvalidOperationException>(suspension);
        Assert.Equal(CustomerAccountStatuses.Active, own.Status);
        Assert.Equal(holder.Id, own.PersonId);
    }

    [UnitFact]
    public async Task GivenAnAccountTheGuardDidNotLock_WhenFinished_ThenItIsAnsweredAsTemporaryAndNothingIsDeleted()
    {
        // Given — the guard locked the holder's own account; since then, they became the sole owner of a scope billed
        // to another, holderless account, whose scope the caller did lock
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var other = new CustomerAccount { PublicId = Guid.NewGuid(), Status = CustomerAccountStatuses.NoPlan };
        await fakes.Accounts.CreateAsync(other);
        var cascade = fakes.Cascade();
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = "Shop", CustomerAccountId = other.Id };
        await fakes.Scopes.CreateAsync(scope);
        await fakes.Locks.LockAsync([scope.Id], systemAdmins: true);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: true));
        var gained = new ScopeOwner { ScopeId = scope.Id, PersonId = holder.Id, Scope = scope, Person = holder };
        scope.Owners.Add(gained);
        holder.ScopeOwnerships.Add(gained);

        // When
        var finish = await cascade.FinishAsync(PersonId, DateTime.UtcNow);

        // Then — stopped before anything is deleted, and the other account was never locked out of order
        Assert.Equal([RelationalErrors.TransientMessage], finish.Errors);
        Assert.Contains($"scopes [] and customer accounts [{other.Id}]", finish.Race);
        Assert.Equal([MetAfterTheLocks("a customer account")], Explained(finish));
        Assert.NotNull(fakes.Scopes.Query().SingleOrDefault(x => x.Id == scope.Id));
        Assert.NotNull(fakes.Accounts.Query().SingleOrDefault(x => x.Id == other.Id));
        Assert.Equal(holder.Id, own.PersonId);
        Assert.Equal([own.Id], fakes.Locks.AccountLocks);
    }

    [UnitFact]
    public async Task GivenAScopeOwnedSinceTheScopeLocks_WhenFinished_ThenItIsAnsweredAsTemporaryAndNothingIsDeleted()
    {
        // Given — the scope locks were taken before the holder gained a billed scope of their own account
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var cascade = fakes.Cascade();
        await fakes.Locks.LockAsync([], systemAdmins: true);
        var gained = await fakes.SoleScopeAsync(holder, own);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: true));

        // When
        var finish = await cascade.FinishAsync(PersonId, DateTime.UtcNow);

        // Then
        Assert.Equal([RelationalErrors.TransientMessage], finish.Errors);
        Assert.Contains($"scopes [{gained.Id}]", finish.Race);
        Assert.Equal([MetAfterTheLocks("a scope")], Explained(finish));
        Assert.NotNull(fakes.Scopes.Query().SingleOrDefault(x => x.Id == gained.Id));
        Assert.Equal(holder.Id, own.PersonId);
    }

    [UnitFact]
    public async Task GivenEverythingLocked_WhenSuspended_ThenTheSoleScopeIsDeletedAndTheAccountHasNoPlan()
    {
        // Given
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var scope = await fakes.SoleScopeAsync(holder, own);
        var cascade = fakes.Cascade();
        await fakes.Locks.LockAsync([scope.Id], systemAdmins: true);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: false));

        // When
        var suspension = await cascade.SuspendAsync(PersonId, DateTime.UtcNow);

        // Then
        Assert.False(suspension.Failed);
        Assert.Equal(CustomerAccountStatuses.NoPlan,
            fakes.Accounts.Query().Single(x => x.Id == own.Id).Status);
        Assert.Equal([own.Id], fakes.Locks.AccountLocks.Distinct());
    }

    // #385: "no scope is billed to it any more" is asked under the account's row lock, or not at all.

    [UnitFact]
    public async Task GivenAHolderlessEmptyAccountTheCallerDidNotLock_WhenDeletedIfOrphaned_ThenItThrowsAndTheAccountStays()
    {
        // Given
        var fakes = new Fakes();
        var orphan = new CustomerAccount { PublicId = Guid.NewGuid(), Status = CustomerAccountStatuses.NoPlan };
        await fakes.Accounts.CreateAsync(orphan);

        // When
        var deletion = () => fakes.Cascade().DeleteIfOrphanedAsync(orphan.Id);

        // Then
        await Assert.ThrowsAsync<InvalidOperationException>(deletion);
        Assert.NotNull(fakes.Accounts.Query().SingleOrDefault(x => x.Id == orphan.Id));
    }

    [UnitFact]
    public async Task GivenAHolderlessEmptyAccountUnderItsLock_WhenDeletedIfOrphaned_ThenItIsDeleted()
    {
        // Given
        var fakes = new Fakes();
        var orphan = new CustomerAccount { PublicId = Guid.NewGuid(), Status = CustomerAccountStatuses.NoPlan };
        await fakes.Accounts.CreateAsync(orphan);
        await fakes.Locks.LockCustomerAccountAsync(orphan.Id);

        // When
        var deletion = await fakes.Cascade().DeleteIfOrphanedAsync(orphan.Id);

        // Then
        Assert.False(deletion.Failed);
        Assert.Null(fakes.Accounts.Query().SingleOrDefault(x => x.Id == orphan.Id));
    }

    // A repository write that fails: its errors are the cascade's answer, and nothing after it is written.

    [UnitFact]
    public async Task GivenTheAccountsUpdateFails_WhenSuspended_ThenItsErrorsAreHandedBack()
    {
        // Given
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var scope = await fakes.SoleScopeAsync(holder, own);
        var cascade = fakes.Cascade(accountWriter: Failing(fakes.Accounts, update: RelationalErrors.TransientMessage));
        await fakes.Locks.LockAsync([scope.Id], systemAdmins: true);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: false));

        // When
        var suspension = await cascade.SuspendAsync(PersonId, DateTime.UtcNow);

        // Then
        Assert.Equal([RelationalErrors.TransientMessage], suspension.Errors);
    }

    [UnitFact]
    public async Task GivenAScopesDeleteFails_WhenFinished_ThenItsErrorsAreHandedBackAndTheAccountIsNotWritten()
    {
        // Given
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var scope = await fakes.SoleScopeAsync(holder, own);
        var cascade = fakes.Cascade(scopeWriter: Failing(fakes.Scopes, delete: RelationalErrors.TransientMessage));
        await fakes.Locks.LockAsync([scope.Id], systemAdmins: true);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: true));

        // When
        var finish = await cascade.FinishAsync(PersonId, DateTime.UtcNow);

        // Then — stopped at the scope: the account is still the holder's, on its plan
        Assert.Equal([RelationalErrors.TransientMessage], finish.Errors);
        var account = fakes.Accounts.Query().Single(x => x.Id == own.Id);
        Assert.Equal(holder.Id, account.PersonId);
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
    }

    [UnitFact]
    public async Task GivenTheAccountsUpdateFails_WhenFinished_ThenItsErrorsAreHandedBackAndTheAccountIsNotDeleted()
    {
        // Given
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var scope = await fakes.SoleScopeAsync(holder, own);
        var cascade = fakes.Cascade(accountWriter: Failing(fakes.Accounts, update: RelationalErrors.ConcurrencyMessage));
        await fakes.Locks.LockAsync([scope.Id], systemAdmins: true);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: true));

        // When
        var finish = await cascade.FinishAsync(PersonId, DateTime.UtcNow);

        // Then
        Assert.Equal([RelationalErrors.ConcurrencyMessage], finish.Errors);
        Assert.NotNull(fakes.Accounts.Query().SingleOrDefault(x => x.Id == own.Id));
    }

    [UnitFact]
    public async Task GivenTheEmptiedAccountsDeleteFails_WhenFinished_ThenItsErrorsAreHandedBack()
    {
        // Given — the holder's only scope goes with them, so their account, left holderless and empty, is deleted
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var scope = await fakes.SoleScopeAsync(holder, own);
        var cascade = fakes.Cascade(accountWriter: Failing(fakes.Accounts, delete: RelationalErrors.TransientMessage));
        await fakes.Locks.LockAsync([scope.Id], systemAdmins: true);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: true));

        // When
        var finish = await cascade.FinishAsync(PersonId, DateTime.UtcNow);

        // Then
        Assert.Equal([RelationalErrors.TransientMessage], finish.Errors);
        Assert.NotNull(fakes.Accounts.Query().SingleOrDefault(x => x.Id == own.Id));
    }

    [UnitFact]
    public async Task GivenTheAccountsDeleteFails_WhenDeletedIfOrphaned_ThenItsErrorsAreHandedBack()
    {
        // Given
        var fakes = new Fakes();
        var orphan = new CustomerAccount { PublicId = Guid.NewGuid(), Status = CustomerAccountStatuses.NoPlan };
        await fakes.Accounts.CreateAsync(orphan);
        await fakes.Locks.LockCustomerAccountAsync(orphan.Id);
        var cascade = fakes.Cascade(accountWriter: Failing(fakes.Accounts, delete: RelationalErrors.IntegrityViolationMessage));

        // When
        var deletion = await cascade.DeleteIfOrphanedAsync(orphan.Id);

        // Then
        Assert.Equal([RelationalErrors.IntegrityViolationMessage], deletion.Errors);
        Assert.NotNull(fakes.Accounts.Query().SingleOrDefault(x => x.Id == orphan.Id));
    }

    // A scheduled pass answers nobody: it throws what the cascade hands back, and its own handling of a failed step
    // rolls the step back.

    [UnitFact]
    public void GivenAFailedCascade_WhenAPassThrowsIt_ThenTheExceptionCarriesItsErrors()
    {
        // Given
        var failed = new CustomerCascadeResult([RelationalErrors.TransientMessage, RelationalErrors.GenericMessage]);

        // When
        var thrown = Assert.Throws<WriteFailedException>(failed.ThrowIfFailed);

        // Then the errors are the cascade's, as a list (#425), and the message is them, for the pass's log
        Assert.Equal([RelationalErrors.TransientMessage, RelationalErrors.GenericMessage], thrown.Errors);
        Assert.Equal($"{RelationalErrors.TransientMessage} | {RelationalErrors.GenericMessage}", thrown.Message);
    }

    [UnitFact]
    public void GivenARacedCascade_WhenAPassThrowsIt_ThenTheExceptionSaysWhatWasFoundUnlocked()
    {
        // Given
        var raced = CustomerCascadeResult.Raced("The deletion would write scopes [7] it didn't lock.", scopes: 1, accounts: 0);

        // When
        var thrown = Assert.Throws<WriteFailedException>(raced.ThrowIfFailed);

        // Then — the pass's log says what happened, where a request is only told to retry
        Assert.Equal("The deletion would write scopes [7] it didn't lock.", thrown.Message);
        Assert.Equal([RelationalErrors.TransientMessage], thrown.Errors);
        Assert.Equal([RelationalErrors.TransientMessage], raced.Errors);
    }

    // A request's handler answers the race as the data store's temporary failure, so its log line would read as an
    // outage: the handler has the result say, for that line, that it was a race and with which kind of row (#426).

    [UnitTheory]
    [InlineData(1, 0, "a scope")]
    [InlineData(3, 0, "scopes")]
    [InlineData(0, 1, "a customer account")]
    [InlineData(0, 2, "customer accounts")]
    [InlineData(1, 1, "a scope and a customer account")]
    [InlineData(2, 2, "scopes and customer accounts")]
    public void GivenARacedCascade_WhenARequestsHandlerExplainsIt_ThenTheReasonNamesTheKindsAndNoRow(
        int scopes, int accounts, string kinds)
    {
        // Given what the cascade found unlocked, which names the rows by their ids, for a pass's log
        var raced = CustomerCascadeResult.Raced(
            "The deletion would write scopes [7041, 7042, 7043] and customer accounts [9051, 9052] it didn't lock.",
            scopes, accounts);

        // When
        var reason = Assert.Single(Explained(raced));

        // Then the request's line is given the kinds alone: no id, and no number at all (NFR-22)
        Assert.Equal(MetAfterTheLocks(kinds), reason);
        Assert.DoesNotMatch(@"\d", reason);
    }

    [UnitFact]
    public void GivenACascadeWhoseWriteFailed_WhenARequestsHandlerExplainsIt_ThenNoReasonIsGiven()
    {
        // Given a write the database could not take just then: the answer a race borrows, and here the truth
        var failed = new CustomerCascadeResult([RelationalErrors.TransientMessage]);

        // When, Then its line stays the one an outage gets
        Assert.Empty(Explained(failed));
        Assert.Empty(Explained(CustomerCascadeResult.Done));
    }

    [UnitFact]
    public void GivenACascadeThatWroteEverything_WhenAPassThrowsItsFailure_ThenNothingIsThrown()
    {
        // Given
        var done = CustomerCascadeResult.Done;

        // When
        done.ThrowIfFailed();

        // Then
        Assert.False(done.Failed);
        Assert.Empty(done.Errors);
    }

    /// <summary>The reasons the result gives a request's log line (<see cref="CustomerCascadeResult.ExplainRace" />).</summary>
    private static List<string> Explained(CustomerCascadeResult result)
    {
        var log = new RecordingServerErrorExplainer();

        result.ExplainRace(log);

        return log.Reasons;
    }

    private static string MetAfterTheLocks(string kinds) =>
        $"the deletion met {kinds} of the person's committed after it took its locks";

    private static ScriptedRepository<T, long> Failing<T>(
        AsyncFakeRepository<T, long> inner, string? update = null, string? delete = null)
        where T : ArturRios.Data.Relational.Core.Entities.Entity<long> =>
        new(inner) { UpdateError = update, DeleteError = delete };

    [UnitFact]
    public async Task GivenAHolderlessAccountStillBilledForAScope_WhenDeletedIfOrphaned_ThenItStays()
    {
        // Given
        var fakes = new Fakes();
        var account = new CustomerAccount { PublicId = Guid.NewGuid(), Status = CustomerAccountStatuses.NoPlan };
        await fakes.Accounts.CreateAsync(account);
        await fakes.Scopes.CreateAsync(new Scope { PublicId = Guid.NewGuid(), Name = "Shop", CustomerAccountId = account.Id });
        await fakes.Locks.LockCustomerAccountAsync(account.Id);

        // When
        await fakes.Cascade().DeleteIfOrphanedAsync(account.Id);

        // Then
        Assert.NotNull(fakes.Accounts.Query().SingleOrDefault(x => x.Id == account.Id));
    }

    [UnitFact]
    public async Task GivenNoAccount_WhenDeletedIfOrphaned_ThenNothingIsAskedOrLocked()
    {
        // Given — an unbilled scope's deletion passes no account
        var fakes = new Fakes();

        // When
        await fakes.Cascade().DeleteIfOrphanedAsync(null);

        // Then
        Assert.Empty(fakes.Locks.AccountLocks);
    }
}
