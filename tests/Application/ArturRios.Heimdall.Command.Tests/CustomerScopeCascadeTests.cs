using ArturRios.Billing;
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

        public CustomerScopeCascade Cascade() => new(
            new DeletionImpactReader(Scopes, Persons, new BillingOptions(), new NullBillingProvider()),
            Scopes, Scopes, Persons, GoogleUsers, Applications, Accounts, Accounts,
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
        await cascade.SuspendAsync(PersonId, DateTime.UtcNow);

        // Then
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
        await fakes.Cascade().DeleteIfOrphanedAsync(orphan.Id);

        // Then
        Assert.Null(fakes.Accounts.Query().SingleOrDefault(x => x.Id == orphan.Id));
    }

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
