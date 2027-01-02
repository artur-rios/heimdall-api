using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A holderless customer account goes with its last scope (UC-05, UC-82, FR-BI-11), also when its last scopes
///     leave it in two transactions at once (#385), against the real database and as the runtime login. Each
///     transaction asks "is a scope still billed to it?" after removing its own; without the account's row lock
///     each sees the scope the other has removed and not yet committed, neither deletes the account, and it is
///     left with no holder and no scope, where nothing deletes it any more.
/// </summary>
/// <remarks>
///     The overlap is made, not hoped for, with the interceptors of <see cref="LockOrderTests" />: the first
///     request is held inside its transaction, before it asks (<see cref="PauseAfter" />); the second is started and
///     runs until PostgreSQL reports it waiting on a lock, or until it is about to commit
///     (<see cref="PauseBeforeCommit" />), having asked; then the first goes on, asks and commits, and the second
///     is let go.
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class OrphanedCustomerAccountTests(PostgresFixture db)
{
    [FunctionalFact]
    public async Task GivenAHolderlessAccountsLastTwoScopes_WhenBothAreHardDeletedAtOnce_ThenTheAccountIsDeletedToo()
    {
        // Given a holderless account with two frozen scopes, and the hard delete of one held inside its transaction
        var account = await HolderlessAccountAsync();
        var first = await FrozenScopeAsync(account);
        var second = await FrozenScopeAsync(account);
        await LeaveHolderlessAsync(account);
        var hold = PauseAfter.FirstWriteInTransaction();
        var commit = new PauseBeforeCommit();
        await using var held = Runtime(hold);
        await using var other = Runtime(commit);

        // When the other scope is hard-deleted before the first deletion has asked whether the account is empty
        var (deletion, otherDeletion, waited) = await OverlapAsync(
            hold,
            () => HardDeleteScope(held).HandleAsync(new HardDeleteScopeCommand { Id = first.PublicId }),
            other,
            commit,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = second.PublicId }));

        // Then both scopes are gone, and the account with them: the second deletion waited for the first
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.True(otherDeletion.Success, string.Join(" | ", otherDeletion.Errors));
        Assert.False(await ScopeExistsAsync(first));
        Assert.False(await ScopeExistsAsync(second));
        Assert.False(await AccountExistsAsync(account), "The account was left with no holder and no scope.");
        Assert.True(waited, "The second deletion never waited for the account's row.");
    }

    [FunctionalFact]
    public async Task GivenAHolderlessAccountsLastTwoScopes_WhenOneIsHardDeletedWhileTheOtherIsMoved_ThenTheAccountIsDeletedToo()
    {
        // Given a holderless account with two frozen scopes, an account of the second scope's co-owner, and the hard
        // delete of the first scope held inside its transaction
        var account = await HolderlessAccountAsync();
        var first = await FrozenScopeAsync(account);
        var second = await FrozenScopeAsync(account);
        await LeaveHolderlessAsync(account);
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [second] });
        var target = await CustomerSeeds.AccountAsync(db, holder: coOwner);
        var hold = PauseAfter.FirstWriteInTransaction();
        var commit = new PauseBeforeCommit();
        await using var held = Runtime(hold);
        await using var other = Runtime(commit);

        // When the second scope is moved to its co-owner's account (UC-82) before the deletion has asked
        var (deletion, move, waited) = await OverlapAsync(
            hold,
            () => HardDeleteScope(held).HandleAsync(new HardDeleteScopeCommand { Id = first.PublicId }),
            other,
            commit,
            () => MoveScope(other).HandleAsync(
                new MoveScopeToCustomerAccountCommand { ScopeId = second.PublicId, AccountId = target.PublicId }));

        // Then the scope is billed to the target, and the account both left is gone
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.True(move.Success, string.Join(" | ", move.Errors));
        Assert.False(await ScopeExistsAsync(first));
        Assert.Equal(target.Id, await BilledToAsync(second));
        Assert.False(await AccountExistsAsync(account), "The account was left with no holder and no scope.");
        Assert.True(await AccountExistsAsync(target));
        Assert.True(waited, "The move never waited for the account's row.");
    }

    [FunctionalFact]
    public async Task GivenAHolderlessAccountsLastTwoScopes_WhenOneIsHardDeletedWhileTheOthersSoleOwnerIs_ThenTheAccountIsDeletedToo()
    {
        // Given a holderless account with two frozen scopes, the second one owned by one person alone, and the hard
        // delete of the first scope held inside its transaction
        var account = await HolderlessAccountAsync();
        var first = await FrozenScopeAsync(account);
        var second = await CustomerSeeds.BilledScopeAsync(db, account);
        var soleOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [second] });
        await LeaveHolderlessAsync(account);
        var hold = PauseAfter.FirstWriteInTransaction();
        var commit = new PauseBeforeCommit();
        await using var held = Runtime(hold);
        await using var other = Runtime(commit);

        // When that owner is hard-deleted (UC-10), which takes the second scope with them, before the deletion has asked
        var (deletion, personDeletion, waited) = await OverlapAsync(
            hold,
            () => HardDeleteScope(held).HandleAsync(new HardDeleteScopeCommand { Id = first.PublicId }),
            other,
            commit,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = soleOwner.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then both scopes are gone, and the account with them
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.True(personDeletion.Success, string.Join(" | ", personDeletion.Errors));
        Assert.False(await ScopeExistsAsync(first));
        Assert.False(await ScopeExistsAsync(second));
        Assert.False(await AccountExistsAsync(account), "The account was left with no holder and no scope.");
        Assert.True(waited, "The person's deletion never waited for the account's row.");
    }

    [FunctionalFact]
    public async Task GivenAScopeBilledToAnotherHolderlessAccountSinceItWasRead_WhenHardDeleted_ThenThatAccountIsDeleted()
    {
        // Given a scope billed to one account, and its hard delete held after it read the scope, before its lock
        var readWith = await HolderlessAccountAsync();
        await FrozenScopeAsync(readWith);
        var scope = await FrozenScopeAsync(readWith);
        var billedSince = await HolderlessAccountAsync();
        await LeaveHolderlessAsync(readWith);
        await LeaveHolderlessAsync(billedSince);
        var hold = new PauseBefore("SELECT 1 FROM heimdall.scope");
        await using var held = Runtime(hold);
        var deletion = HardDeleteScope(held).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId });
        await Task.WhenAny(hold.Reached, deletion).WaitAsync(TimeSpan.FromSeconds(30));

        // When the scope is billed to another holderless account meanwhile, as a move and its new holder's hard
        // deletion would leave it, and the deletion goes on
        await using (var context = db.CreateContext())
        {
            await context.Scopes.Where(x => x.Id == scope.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.CustomerAccountId, billedSince.Id));
        }

        hold.Resume();
        var output = await deletion;

        // Then the account the scope was billed to when it was deleted goes with it, and the other keeps its scope
        Assert.True(output.Success, string.Join(" | ", output.Errors));
        Assert.False(await ScopeExistsAsync(scope));
        Assert.False(await AccountExistsAsync(billedSince), "The account was left with no holder and no scope.");
        Assert.True(await AccountExistsAsync(readWith));
    }

    /// <summary>
    ///     Runs <paramref name="first" /> until <paramref name="hold" /> holds it, starts <paramref name="second" />
    ///     and waits until the database reports it waiting on a lock, or until it has reached its commit, then lets
    ///     the first finish and the second after it.
    /// </summary>
    /// <returns>Both results, and whether the second was seen waiting on a lock.</returns>
    private async Task<(TFirst First, TSecond Second, bool Waited)> OverlapAsync<TFirst, TSecond>(
        PauseAfter hold, Func<Task<TFirst>> first, AppDbContext secondContext, PauseBeforeCommit secondCommit,
        Func<Task<TSecond>> second)
    {
        var secondPid = await LockWaits.OpenAndGetPidAsync(secondContext);
        var firstRun = first();

        // Either the hold is reached, or the first request ended early, which the awaits below report.
        await Task.WhenAny(hold.Reached, firstRun).WaitAsync(TimeSpan.FromSeconds(30));

        var secondRun = second();
        var waited = await LockWaits.WaitUntilBlockedOrDoneAsync(
            db, secondPid, Task.WhenAny(secondRun, secondCommit.Reached));

        // The first asks and commits while the second is waiting, or has asked and not committed.
        hold.Resume();
        await Task.WhenAny(firstRun).WaitAsync(TimeSpan.FromSeconds(30));
        secondCommit.Resume();

        // Both are awaited before either result is read, so neither is left running on a context being disposed.
        await Task.WhenAll(firstRun, secondRun);

        return (await firstRun, await secondRun, waited);
    }

    /// <summary>An account without a plan, still with its holder so that scopes can be seeded under it.</summary>
    private Task<CustomerAccount> HolderlessAccountAsync() =>
        CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);

    /// <summary>A scope billed to <paramref name="account" /> that another owner keeps.</summary>
    private async Task<Scope> FrozenScopeAsync(CustomerAccount account)
    {
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        return scope;
    }

    /// <summary>Removes the account's holder, which leaves it holderless as their hard deletion does (UC-10).</summary>
    private async Task LeaveHolderlessAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        await context.Persons.Where(x => x.Id == account.PersonId).ExecuteDeleteAsync();
        Assert.Null(await context.CustomerAccounts.Where(x => x.Id == account.Id).Select(x => x.PersonId).SingleAsync());
    }

    private async Task<bool> AccountExistsAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AnyAsync(x => x.Id == account.Id);
    }

    private async Task<bool> ScopeExistsAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.AnyAsync(x => x.Id == scope.Id);
    }

    private async Task<long?> BilledToAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.Where(x => x.Id == scope.Id).Select(x => x.CustomerAccountId).SingleAsync();
    }

    private AppDbContext Runtime(params IInterceptor[] interceptors) =>
        PostgresFixture.CreateContext(db.RuntimeConnectionString, interceptors);

    private static HardDeleteScopeCommandHandler HardDeleteScope(AppDbContext context) => new(
        new EfRepository<Scope, long>(context),
        new EfRepository<Scope, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<GoogleUser, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<ScopePermission, long>(context),
        new ErasedSubjects(context),
        new ScopeCascades(context),
        new WriteTransactions(context),
        new InvariantLocks(context),
        TestCustomerScopeCascade.For(context));

    private static MoveScopeToCustomerAccountCommandHandler MoveScope(AppDbContext context) => new(
        new MoveScopeToCustomerAccountCommandValidator(),
        new EfRepository<Scope, long>(context),
        new EfRepository<CustomerAccount, long>(context),
        new AtomicWrites(context),
        TestCustomerLimits.For(context),
        TestCustomerScopeCascade.For(context),
        new WriteTransactions(context),
        new InvariantLocks(context));

    private static HardDeletePersonCommandHandler HardDeletePerson(AppDbContext context) => new(
        new EfRepository<Person, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<PasswordResetToken, long>(context),
        new EfRepository<PasswordResetToken, long>(context),
        new EfRepository<EmailVerificationToken, long>(context),
        new EfRepository<EmailVerificationToken, long>(context),
        new ErasedSubjects(context),
        new ScopeCascades(context),
        new WriteTransactions(context),
        new InvariantLocks(context),
        TestCustomerScopeCascade.For(context),
        TestServerErrors.OutsideARequest);
}
