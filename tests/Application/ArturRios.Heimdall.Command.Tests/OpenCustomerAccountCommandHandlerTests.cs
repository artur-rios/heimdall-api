using ArturRios.Billing;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for OpenCustomerAccountCommandHandler (UC-80): the opening takes the System Admin set's lock, which a
// deletion of the person holds, in its own transaction, and decides on the person as read under it (#411). The lock
// itself, against PostgreSQL and beside each deletion, is proven by AccountOpeningLockTests and LockOrderTests; the
// other flows by CustomerAccountControllerTests.
public class OpenCustomerAccountCommandHandlerTests
{
    private readonly AsyncFakeRepository<CustomerAccount, long> _accounts = new();
    private readonly AsyncFakeRepository<Person, long> _persons = new();

    private OpenCustomerAccountCommandHandler Handler(
        InMemoryWriteTransactions? transactions = null, InMemoryInvariantLocks? locks = null)
    {
        var limits = new Mock<ICustomerLimits>();
        limits.Setup(x => x.UsageAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerUsage(0, 0));

        return new OpenCustomerAccountCommandHandler(
            new OpenCustomerAccountCommandValidator(),
            _persons,
            _accounts,
            new CustomerAccountViews(_accounts, limits.Object, new BillingOptions(), new NullBillingProvider()),
            transactions ?? InMemoryWriteTransactions.Instance,
            locks ?? InMemoryInvariantLocks.Instance);
    }

    private async Task<Person> SeedAsync(Roles role = Roles.ScopeAdmin)
    {
        var person = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Ada",
            Email = "ada@test.local",
            RoleId = (long)role
        };
        await _persons.CreateAsync(person);

        return person;
    }

    private static OpenCustomerAccountCommand Command(Person person) => new() { PersonId = person.PublicId };

    [UnitFact]
    public async Task GivenALiveScopeAdmin_WhenOpening_ThenTheSystemAdminSetIsLockedInATransactionThatCommits()
    {
        // Given
        var person = await SeedAsync();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks();

        // When
        var output = await Handler(transactions, locks).HandleAsync(Command(person));

        // Then the one lock is the set's, with no scope's and no account's
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Equal([CustomerAccountMessages.AccountOpened], output.Messages);
        Assert.Equal(1, locks.SystemAdminLocks);
        Assert.Empty(Assert.Single(locks.ScopeLocks));
        Assert.Empty(locks.AccountLocks);
        Assert.Equal(1, transactions.Begun);
        Assert.Equal(1, transactions.Committed);
        var account = Assert.Single(_accounts.Query());
        Assert.Equal(person.Id, account.PersonId);
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.Equal(account.PublicId, output.Data!.Id);
    }

    [UnitFact]
    public async Task GivenThePersonDeletedWhileTheLockWasAwaited_WhenOpening_ThenPersonNotFoundAndNothingCommitted()
    {
        // Given — the person's logical deletion held the set while the opening waited
        var person = await SeedAsync();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks
        {
            OnLock = () =>
            {
                person.IsDeleted = true;
                return Task.CompletedTask;
            }
        };

        // When
        var output = await Handler(transactions, locks).HandleAsync(Command(person));

        // Then — the opening read the person under the lock (AF-80a)
        Assert.Equal([PersonMessages.PersonNotFound], output.Errors);
        Assert.Empty(_accounts.Query());
        Assert.Equal(0, transactions.Committed);
        Assert.Equal(1, transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenThePersonHardDeletedWhileTheLockWasAwaited_WhenOpening_ThenPersonNotFoundAndNothingCommitted()
    {
        // Given — the person's hard deletion held the set while the opening waited
        var person = await SeedAsync();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks { OnLock = async () => await _persons.DeleteAsync(person) };

        // When
        var output = await Handler(transactions, locks).HandleAsync(Command(person));

        // Then
        Assert.Equal([PersonMessages.PersonNotFound], output.Errors);
        Assert.Empty(_accounts.Query());
        Assert.Equal(0, transactions.Committed);
    }

    [UnitFact]
    public async Task GivenAnAccountOpenedWhileTheLockWasAwaited_WhenOpening_ThenAccountAlreadyExistsAndNothingCommitted()
    {
        // Given — another opening for the same person held the set while this one waited
        var person = await SeedAsync();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks
        {
            OnLock = () =>
            {
                person.CustomerAccount = new CustomerAccount { PersonId = person.Id };
                return Task.CompletedTask;
            }
        };

        // When
        var output = await Handler(transactions, locks).HandleAsync(Command(person));

        // Then — AF-80b, decided under the lock
        Assert.Equal([CustomerAccountMessages.AccountAlreadyExists], output.Errors);
        Assert.Empty(_accounts.Query());
        Assert.Equal(0, transactions.Committed);
    }

    [UnitTheory]
    [InlineData(Roles.User)]
    [InlineData(Roles.SystemAdmin)]
    public async Task GivenAPersonWhoIsNotAScopeAdmin_WhenOpening_ThenRefusedAndNothingCommitted(Roles role)
    {
        // Given
        var person = await SeedAsync(role);
        var transactions = new InMemoryWriteTransactions();

        // When
        var output = await Handler(transactions).HandleAsync(Command(person));

        // Then
        Assert.Equal([CustomerAccountMessages.PersonNotScopeAdmin], output.Errors);
        Assert.Empty(_accounts.Query());
        Assert.Equal(0, transactions.Committed);
        Assert.Equal(1, transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenNoPersonNamed_WhenOpening_ThenRefusedBeforeAnyLockIsTaken()
    {
        // Given
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks();

        // When
        var output = await Handler(transactions, locks).HandleAsync(new OpenCustomerAccountCommand());

        // Then — AF-80d waits for nobody
        Assert.Equal([CustomerAccountMessages.PersonRequired], output.Errors);
        Assert.Equal(0, transactions.Begun);
        Assert.Equal(0, locks.SystemAdminLocks);
    }
}
