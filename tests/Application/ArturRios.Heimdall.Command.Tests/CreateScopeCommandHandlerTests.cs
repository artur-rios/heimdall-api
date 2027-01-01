using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using FluentValidation;
using FluentValidation.Results;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for CreateScopeCommandHandler (UC-01).
// Cover the main flow plus alternative flows AF-01a (name exists), AF-01b (invalid input / no owner),
// and AF-01d (owner is not a valid ScopeAdmin). AF-01c (not System Admin) is a functional concern.
public class CreateScopeCommandHandlerTests
{
    private static Mock<IValidator<CreateScopeCommand>> ValidValidator()
    {
        var validator = new Mock<IValidator<CreateScopeCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<CreateScopeCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());
        return validator;
    }

    private static async Task<(AsyncFakeRepository<Person, long>, Guid)> PersonsWithScopeAdminOwner()
    {
        var persons = new AsyncFakeRepository<Person, long>();
        var ownerId = Guid.NewGuid();
        await persons.CreateAsync(new Person
        {
            PublicId = ownerId,
            RoleId = (long)Roles.ScopeAdmin,
            IsDeleted = false
        });
        return (persons, ownerId);
    }

    [UnitFact]
    public async Task GivenUniqueNameAndValidOwner_WhenHandlingCreateScope_ThenScopeIsCreated()
    {
        // Given
        var (persons, ownerId) = await PersonsWithScopeAdminOwner();
        var scopes = new AsyncFakeRepository<Scope, long>();
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, new AsyncFakeRepository<CustomerAccount, long>(),
            Mock.Of<ICustomerLimits>(), InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);
        var command = new CreateScopeCommand { Name = "Acme", Description = "Acme scope", OwnerIds = [ownerId] };

        // When
        var output = await handler.HandleAsync(command);

        // Then — output
        Assert.True(output.Success);
        Assert.NotNull(output.Data);
        Assert.Equal("Acme", output.Data!.Name);
        Assert.Equal([ownerId], output.Data.OwnerIds);
        Assert.Contains(ScopeMessages.ScopeCreatedSuccessfully, output.Messages);

        // Then — a scope with one SCOPE_OWNER row was stored
        var stored = (await scopes.GetAllAsync()).Data!.Single();
        Assert.Equal("Acme", stored.Name);
        Assert.Single(stored.Owners);
    }

    [UnitFact]
    public async Task GivenSystemAdminOwner_WhenHandlingCreateScope_ThenScopeIsCreatedWithThatOwner()
    {
        // Given a live SystemAdmin named as the initial owner — the System Admin creating the scope
        // may own it themselves (FR-SC-08)
        var persons = new AsyncFakeRepository<Person, long>();
        var ownerId = Guid.NewGuid();
        await persons.CreateAsync(new Person { PublicId = ownerId, RoleId = (long)Roles.SystemAdmin });
        var scopes = new AsyncFakeRepository<Scope, long>();
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, new AsyncFakeRepository<CustomerAccount, long>(),
            Mock.Of<ICustomerLimits>(), InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);
        var command = new CreateScopeCommand { Name = "Acme", OwnerIds = [ownerId] };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal([ownerId], output.Data!.OwnerIds);
        Assert.Single((await scopes.GetAllAsync()).Data!.Single().Owners);
    }

    [UnitFact]
    public async Task GivenNameAlreadyExists_WhenHandlingCreateScope_ThenReturnsNameAlreadyExistsError()
    {
        // Given a store that already contains a scope named "Acme"
        var (persons, ownerId) = await PersonsWithScopeAdminOwner();
        var scopes = new AsyncFakeRepository<Scope, long>();
        await scopes.CreateAsync(new Scope { Name = "Acme" });
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, new AsyncFakeRepository<CustomerAccount, long>(),
            Mock.Of<ICustomerLimits>(), InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);
        var command = new CreateScopeCommand { Name = "Acme", OwnerIds = [ownerId] };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.NameAlreadyExists, output.Errors);
    }

    [UnitFact]
    public async Task GivenInvalidInput_WhenHandlingCreateScope_ThenReturnsValidationError()
    {
        // Given a validator that reports a failure (AF-01b)
        var validator = new Mock<IValidator<CreateScopeCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<CreateScopeCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult([new ValidationFailure("OwnerIds", ScopeMessages.AtLeastOneOwnerRequired)]));
        var persons = new AsyncFakeRepository<Person, long>();
        var scopes = new AsyncFakeRepository<Scope, long>();
        var handler = new CreateScopeCommandHandler(validator.Object, scopes, persons, scopes, new AsyncFakeRepository<CustomerAccount, long>(),
            Mock.Of<ICustomerLimits>(), InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);
        var command = new CreateScopeCommand { Name = "Acme", OwnerIds = [] };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.AtLeastOneOwnerRequired, output.Errors);
    }

    [UnitFact]
    public async Task GivenOwnerIsUser_WhenHandlingCreateScope_ThenReturnsOwnerNotValidError()
    {
        // Given a person with the User role, who may not own a scope (AF-01d)
        var persons = new AsyncFakeRepository<Person, long>();
        var ownerId = Guid.NewGuid();
        await persons.CreateAsync(new Person { PublicId = ownerId, RoleId = (long)Roles.User });
        var scopes = new AsyncFakeRepository<Scope, long>();
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, new AsyncFakeRepository<CustomerAccount, long>(),
            Mock.Of<ICustomerLimits>(), InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);
        var command = new CreateScopeCommand { Name = "Acme", OwnerIds = [ownerId] };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.OwnerNotValidScopeAdmin, output.Errors);
    }

    [UnitFact]
    public async Task GivenDeletedScopeAdminOwner_WhenHandlingCreateScope_ThenReturnsOwnerNotValidError()
    {
        // Given a logically deleted ScopeAdmin named as the initial owner (AF-01d)
        var persons = new AsyncFakeRepository<Person, long>();
        var ownerId = Guid.NewGuid();
        await persons.CreateAsync(new Person
        {
            PublicId = ownerId,
            RoleId = (long)Roles.ScopeAdmin,
            IsDeleted = true
        });
        var scopes = new AsyncFakeRepository<Scope, long>();
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, new AsyncFakeRepository<CustomerAccount, long>(),
            Mock.Of<ICustomerLimits>(), InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);
        var command = new CreateScopeCommand { Name = "Acme", OwnerIds = [ownerId] };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.OwnerNotValidScopeAdmin, output.Errors);
    }

    [UnitFact]
    public async Task GivenNameExistsDifferentCase_WhenHandlingCreateScope_ThenReturnsNameAlreadyExistsError()
    {
        // Given a store already containing a scope named "Acme"; the request differs only by case
        // (name uniqueness is case-insensitive)
        var (persons, ownerId) = await PersonsWithScopeAdminOwner();
        var scopes = new AsyncFakeRepository<Scope, long>();
        await scopes.CreateAsync(new Scope { Name = "Acme" });
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, new AsyncFakeRepository<CustomerAccount, long>(),
            Mock.Of<ICustomerLimits>(), InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance);
        var command = new CreateScopeCommand { Name = "ACME", OwnerIds = [ownerId] };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.NameAlreadyExists, output.Errors);
    }

    // FR-BI-04, FR-BI-06: a customer's scope is billed to their account, owned by them, within the plan's limit, and
    // its name is unique within the account.

    private static async Task<(AsyncFakeRepository<Person, long> Persons, AsyncFakeRepository<CustomerAccount, long>
        Accounts, Person Holder, CustomerAccount Account)> CustomerAsync()
    {
        var persons = new AsyncFakeRepository<Person, long>();
        var holder = new Person { PublicId = Guid.NewGuid(), RoleId = (long)Roles.ScopeAdmin };
        await persons.CreateAsync(holder);
        var accounts = new AsyncFakeRepository<CustomerAccount, long>();
        var account = new CustomerAccount { PersonId = holder.Id, Person = holder, PlanId = Plan.StarterId };
        await accounts.CreateAsync(account);
        return (persons, accounts, holder, account);
    }

    private static Mock<ICustomerLimits> Limits(LimitRefusal refusal)
    {
        var limits = new Mock<ICustomerLimits>();
        limits.Setup(x => x.CheckNewScopeAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(refusal);
        return limits;
    }

    private static CreateScopeCommand CustomerCommand(Person holder, string name = "Shop") => new()
    {
        Name = name,
        ActingPersonId = holder.PublicId,
        ActingRole = (int)Roles.ScopeAdmin
    };

    [UnitFact]
    public async Task GivenACustomerHolder_WhenCreating_ThenTheScopeIsBilledAndOwnedByThem()
    {
        // Given
        var (persons, accounts, holder, account) = await CustomerAsync();
        var scopes = new AsyncFakeRepository<Scope, long>();
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, accounts,
            Limits(LimitRefusal.None).Object, InMemoryWriteTransactions.Instance,
            InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(CustomerCommand(holder));

        // Then
        Assert.True(output.Success);
        var scope = Assert.Single(scopes.Query());
        Assert.Equal(account.Id, scope.CustomerAccountId);
        Assert.Equal(holder.Id, Assert.Single(scope.Owners).PersonId);
        Assert.Equal([holder.PublicId], output.Data!.OwnerIds);
    }

    // #393: a customer's scope is decided and written under the account's row lock, on the account as it stands there.

    [UnitFact]
    public async Task GivenACustomerHolder_WhenCreating_ThenTheirAccountIsLockedAndTheCreationCommitted()
    {
        // Given
        var (persons, accounts, holder, account) = await CustomerAsync();
        var scopes = new AsyncFakeRepository<Scope, long>();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks();
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, accounts,
            Limits(LimitRefusal.None).Object, transactions, locks);

        // When
        var output = await handler.HandleAsync(CustomerCommand(holder));

        // Then the account's lock alone was taken, and no scope's: the new scope is a row nobody else can see
        Assert.True(output.Success);
        Assert.Equal([account.Id], locks.AccountLocks);
        Assert.Empty(locks.ScopeLocks);
        Assert.Equal(1, transactions.Begun);
        Assert.Equal(1, transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheLimitIsReachedOnlyOnceTheLockIsHeld_WhenCreating_ThenScopeLimitReachedAndNothingCommitted()
    {
        // Given a limit another creation reaches while this one waits for the account's lock
        var (persons, accounts, holder, _) = await CustomerAsync();
        var scopes = new AsyncFakeRepository<Scope, long>();
        var refusal = LimitRefusal.None;
        var limits = new Mock<ICustomerLimits>();
        limits.Setup(x => x.CheckNewScopeAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => refusal);
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks
        {
            OnAccountLock = () =>
            {
                refusal = LimitRefusal.ScopeLimitReached;
                return Task.CompletedTask;
            }
        };
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, accounts,
            limits.Object, transactions, locks);

        // When
        var output = await handler.HandleAsync(CustomerCommand(holder));

        // Then the limit was asked under the lock
        Assert.Equal([CustomerAccountMessages.ScopeLimitReached], output.Errors);
        Assert.Empty(scopes.Query());
        Assert.Equal(0, transactions.Committed);
        Assert.Equal(1, transactions.RolledBack);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheHolderGoneWhileTheCreationWaitedForTheLock_WhenCreating_ThenNotAccountHolderAndNoScope(
        bool hardDeleted)
    {
        // Given a holder logically deleted (UC-09), or hard-deleted and their account with them (UC-10), by the
        // request that held the account's lock
        var (persons, accounts, holder, account) = await CustomerAsync();
        var scopes = new AsyncFakeRepository<Scope, long>();
        var limits = Limits(LimitRefusal.None);
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks
        {
            OnAccountLock = async () =>
            {
                if (hardDeleted)
                {
                    await accounts.DeleteAsync(account);
                }
                else
                {
                    holder.IsDeleted = true;
                }
            }
        };
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, accounts,
            limits.Object, transactions, locks);

        // When
        var output = await handler.HandleAsync(CustomerCommand(holder));

        // Then AF-01c, decided on the account as read under the lock, before the limit is even asked
        Assert.Equal([CustomerAccountMessages.NotAccountHolder], output.Errors);
        Assert.Equal([account.Id], locks.AccountLocks);
        Assert.Empty(scopes.Query());
        Assert.Equal(0, transactions.Committed);
        limits.Verify(x => x.CheckNewScopeAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenASystemAdmin_WhenCreatingAnUnbilledScope_ThenNoLockIsTaken()
    {
        // Given
        var (persons, ownerId) = await PersonsWithScopeAdminOwner();
        var scopes = new AsyncFakeRepository<Scope, long>();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks();
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes,
            new AsyncFakeRepository<CustomerAccount, long>(), Mock.Of<ICustomerLimits>(), transactions, locks);

        // When
        var output = await handler.HandleAsync(new CreateScopeCommand
        {
            Name = "Acme",
            OwnerIds = [ownerId],
            ActingRole = (int)Roles.SystemAdmin
        });

        // Then no account pays for the scope, so none is locked
        Assert.True(output.Success);
        Assert.Empty(locks.AccountLocks);
        Assert.Equal(0, transactions.Begun);
    }

    [UnitFact]
    public async Task GivenAScopeAdminWithoutAccount_WhenCreating_ThenNotAccountHolder()
    {
        // Given
        var (persons, _, holder, _) = await CustomerAsync();
        var scopes = new AsyncFakeRepository<Scope, long>();
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes,
            new AsyncFakeRepository<CustomerAccount, long>(), Limits(LimitRefusal.None).Object, InMemoryWriteTransactions.Instance,
            InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(CustomerCommand(holder));

        // Then
        Assert.Equal([CustomerAccountMessages.NotAccountHolder], output.Errors);
        Assert.Empty(scopes.Query());
    }

    [UnitTheory]
    [InlineData(LimitRefusal.NotActive, CustomerAccountMessages.AccountNotActive)]
    [InlineData(LimitRefusal.ScopeLimitReached, CustomerAccountMessages.ScopeLimitReached)]
    public async Task GivenALimitRefusal_WhenCreating_ThenItsOwnerMessageAndNoScope(LimitRefusal refusal, string message)
    {
        // Given
        var (persons, accounts, holder, _) = await CustomerAsync();
        var scopes = new AsyncFakeRepository<Scope, long>();
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, accounts,
            Limits(refusal).Object, InMemoryWriteTransactions.Instance,
            InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(CustomerCommand(holder));

        // Then
        Assert.Equal([message], output.Errors);
        Assert.Empty(scopes.Query());
    }

    [UnitFact]
    public async Task GivenTheNameInTheSameAccountInAnotherCase_WhenCreating_ThenNameAlreadyExists()
    {
        // Given
        var (persons, accounts, holder, account) = await CustomerAsync();
        var scopes = new AsyncFakeRepository<Scope, long>();
        await scopes.CreateAsync(new Scope { Name = "shop", CustomerAccountId = account.Id });
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, accounts,
            Limits(LimitRefusal.None).Object, InMemoryWriteTransactions.Instance,
            InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(CustomerCommand(holder, "SHOP"));

        // Then
        Assert.Equal([ScopeMessages.NameAlreadyExists], output.Errors);
    }

    [UnitFact]
    public async Task GivenTheNameOnlyInAnotherAccountOrUnbilled_WhenCreating_ThenCreated()
    {
        // Given
        var (persons, accounts, holder, account) = await CustomerAsync();
        var scopes = new AsyncFakeRepository<Scope, long>();
        await scopes.CreateAsync(new Scope { Name = "Shop", CustomerAccountId = account.Id + 1 });
        await scopes.CreateAsync(new Scope { Name = "Shop" });
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes, accounts,
            Limits(LimitRefusal.None).Object, InMemoryWriteTransactions.Instance,
            InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(CustomerCommand(holder));

        // Then
        Assert.True(output.Success);
    }

    [UnitFact]
    public async Task GivenASystemAdminAndANameOnlyInACustomersAccount_WhenCreating_ThenCreatedUnbilled()
    {
        // Given
        var (persons, ownerId) = await PersonsWithScopeAdminOwner();
        var scopes = new AsyncFakeRepository<Scope, long>();
        await scopes.CreateAsync(new Scope { Name = "Acme", CustomerAccountId = 7 });
        var handler = new CreateScopeCommandHandler(ValidValidator().Object, scopes, persons, scopes,
            new AsyncFakeRepository<CustomerAccount, long>(), Limits(LimitRefusal.None).Object, InMemoryWriteTransactions.Instance,
            InMemoryInvariantLocks.Instance);

        // When
        var output = await handler.HandleAsync(new CreateScopeCommand
        {
            Name = "acme",
            OwnerIds = [ownerId],
            ActingRole = (int)Roles.SystemAdmin
        });

        // Then
        Assert.True(output.Success);
        Assert.Null(scopes.Query().Single(x => x.Name == "acme").CustomerAccountId);
    }
}
