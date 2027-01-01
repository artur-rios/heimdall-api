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
// those locks — an ownership gained since, which nothing locks — is refused with an exception, so the transaction
// rolls back, rather than written unlocked or locked out of the ascending order. The locks themselves, and the
// cascade's writes, are the functional suite's (CustomerScopeCascadeTests in WebApi.Tests).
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
    public async Task GivenAScopeOwnedSinceTheScopeLocks_WhenSuspended_ThenItThrowsAndNothingIsWritten()
    {
        // Given — the caller locked the holder's scopes while they owned none, then they gained a billed one
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var cascade = fakes.Cascade();
        await fakes.Locks.LockAsync([], systemAdmins: true);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: false));
        var gained = await fakes.SoleScopeAsync(holder, own);

        // When
        var suspension = () => cascade.SuspendAsync(PersonId, DateTime.UtcNow);

        // Then
        await Assert.ThrowsAsync<InvalidOperationException>(suspension);
        Assert.False(gained.IsDeleted);
        Assert.Equal(CustomerAccountStatuses.Active, own.Status);
    }

    [UnitFact]
    public async Task GivenAnAccountTheGuardDidNotLock_WhenFinished_ThenItThrowsAndNothingIsDeleted()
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
        var finish = () => cascade.FinishAsync(PersonId, DateTime.UtcNow);

        // Then — refused before anything is deleted, and the other account was never locked out of order
        await Assert.ThrowsAsync<InvalidOperationException>(finish);
        Assert.NotNull(fakes.Scopes.Query().SingleOrDefault(x => x.Id == scope.Id));
        Assert.NotNull(fakes.Accounts.Query().SingleOrDefault(x => x.Id == other.Id));
        Assert.Equal(holder.Id, own.PersonId);
        Assert.Equal([own.Id], fakes.Locks.AccountLocks);
    }

    [UnitFact]
    public async Task GivenAScopeOwnedSinceTheScopeLocks_WhenFinished_ThenItThrowsAndNothingIsDeleted()
    {
        // Given — the scope locks were taken before the holder gained a billed scope of their own account
        var fakes = new Fakes();
        var (holder, own) = await fakes.HolderAsync();
        var cascade = fakes.Cascade();
        await fakes.Locks.LockAsync([], systemAdmins: true);
        var gained = await fakes.SoleScopeAsync(holder, own);
        Assert.False(await cascade.SubscriptionBlocksUnderLockAsync(PersonId, permanent: true));

        // When
        var finish = () => cascade.FinishAsync(PersonId, DateTime.UtcNow);

        // Then
        await Assert.ThrowsAsync<InvalidOperationException>(finish);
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
        var thrown = Assert.Throws<InvalidOperationException>(failed.ThrowIfFailed);

        // Then
        Assert.Equal($"{RelationalErrors.TransientMessage} | {RelationalErrors.GenericMessage}", thrown.Message);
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
