using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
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
using Microsoft.Extensions.Logging;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for GrantComplimentaryPlanCommandHandler (UC-80): the grant takes the account's row lock in its own
// transaction and decides on what it reads under it (G1). The lock itself, against PostgreSQL, is proven by
// CustomerAccountControllerTests and RunCustomerBillingTests; the other flows by CustomerAccountControllerTests.
public class GrantComplimentaryPlanCommandHandlerTests
{
    /// <summary>The configured provider's name, when billing is on.</summary>
    private const string Configured = "fake";

    private readonly AsyncFakeRepository<CustomerAccount, long> _accounts = new();
    private readonly RecordingLogger<GrantComplimentaryPlanCommandHandler> _logs = new();

    private GrantComplimentaryPlanCommandHandler Handler(
        InMemoryWriteTransactions? transactions = null, InMemoryInvariantLocks? locks = null, bool billingOn = true,
        IAsyncRepository<CustomerAccount, long>? accounts = null)
    {
        var limits = new Mock<ICustomerLimits>();
        limits.Setup(x => x.UsageAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerUsage(0, 0));
        var billing = billingOn ? new BillingOptions { Provider = Configured } : new BillingOptions();
        IBillingProvider provider = new NullBillingProvider();

        if (billingOn)
        {
            var configured = new Mock<IBillingProvider>();
            configured.SetupGet(x => x.Name).Returns(Configured);
            provider = configured.Object;
        }

        return new GrantComplimentaryPlanCommandHandler(
            new GrantComplimentaryPlanCommandValidator(),
            accounts ?? _accounts,
            new CustomerAccountViews(_accounts, limits.Object, billing, provider),
            transactions ?? InMemoryWriteTransactions.Instance,
            locks ?? InMemoryInvariantLocks.Instance,
            billing,
            provider,
            _logs);
    }

    private async Task<CustomerAccount> SeedAsync(Action<CustomerAccount>? configure = null)
    {
        var account = new CustomerAccount
        {
            PublicId = Guid.NewGuid(),
            Person = new Person { PublicId = Guid.NewGuid(), Name = "Ada", Email = "ada@test.local" },
            PersonId = Random.Shared.NextInt64(1, long.MaxValue),
            Status = CustomerAccountStatuses.NoPlan,
            CreatedAt = DateTime.UtcNow
        };
        configure?.Invoke(account);
        await _accounts.CreateAsync(account);

        return account;
    }

    private static GrantComplimentaryPlanCommand Command(CustomerAccount account) =>
        new() { AccountId = account.PublicId, Plan = "scale" };

    [UnitFact]
    public async Task GivenAnAccount_WhenGranting_ThenItsRowIsLockedInATransactionThatCommits()
    {
        // Given
        var account = await SeedAsync();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks();

        // When
        var output = await Handler(transactions, locks).HandleAsync(Command(account));

        // Then
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Equal([account.Id], locks.AccountLocks);
        Assert.Equal(1, transactions.Begun);
        Assert.Equal(1, transactions.Committed);
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
    }

    [UnitFact]
    public async Task GivenTheAccountDeletedWhileTheLockWasAwaited_WhenGranting_ThenAccountNotFoundAndNothingCommitted()
    {
        // Given — the holder's deletion removed the account while the grant waited for its row
        var account = await SeedAsync();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks { OnAccountLock = async () => await _accounts.DeleteAsync(account) };

        // When
        var output = await Handler(transactions, locks).HandleAsync(Command(account));

        // Then — the grant read the account again under the lock
        Assert.False(output.Success);
        Assert.Equal([CustomerAccountMessages.AccountNotFound], output.Errors);
        Assert.Equal(0, transactions.Committed);
        Assert.Equal(1, transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenTheHolderDeletedWhileTheLockWasAwaited_WhenGranting_ThenFrozenAndNothingCommitted()
    {
        // Given
        var account = await SeedAsync();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks
        {
            OnAccountLock = () =>
            {
                account.Person!.IsDeleted = true;
                return Task.CompletedTask;
            }
        };

        // When
        var output = await Handler(transactions, locks).HandleAsync(Command(account));

        // Then
        Assert.Equal([CustomerAccountMessages.AccountFrozen], output.Errors);
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.Equal(0, transactions.Committed);
    }

    // G2, AF-80g: while the provider bills the account — paid up, or past due and retrying the card — a grant would
    // leave the customer charged on a free plan; the customer cancels first.
    [UnitTheory]
    [InlineData(CustomerAccountStatuses.Active)]
    [InlineData(CustomerAccountStatuses.PastDue)]
    public async Task GivenALiveSubscription_WhenGranting_ThenRefusedAndTheAccountUnchanged(
        CustomerAccountStatuses status)
    {
        // Given
        var account = await SeedAsync(x =>
        {
            x.Status = status;
            x.PlanId = Plan.GrowthId;
            x.BillingSubscriptionId = "sub_live";
            x.BillingProvider = Configured;
        });
        var transactions = new InMemoryWriteTransactions();

        // When
        var output = await Handler(transactions).HandleAsync(Command(account));

        // Then
        Assert.False(output.Success);
        Assert.Equal([CustomerAccountMessages.HasLiveSubscription], output.Errors);
        Assert.Equal(status, account.Status);
        Assert.Equal(Plan.GrowthId, account.PlanId);
        Assert.False(account.IsComplimentary);
        Assert.Equal(0, transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheSubscriptionEndedWhileTheLockWasAwaited_WhenGranting_ThenGranted()
    {
        // Given — the customer canceled, and the provider's canceled event held the row while the grant waited
        var account = await SeedAsync(x =>
        {
            x.Status = CustomerAccountStatuses.PastDue;
            x.PlanId = Plan.GrowthId;
            x.BillingSubscriptionId = "sub_live";
            x.BillingProvider = Configured;
        });
        var locks = new InMemoryInvariantLocks
        {
            OnAccountLock = () =>
            {
                account.BillingSubscriptionId = null;
                return Task.CompletedTask;
            }
        };

        // When
        var output = await Handler(locks: locks).HandleAsync(Command(account));

        // Then — the subscription was checked under the lock
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.True(account.IsComplimentary);
    }

    [UnitFact]
    public async Task GivenASubscriptionStartedWhileTheLockWasAwaited_WhenGranting_ThenRefused()
    {
        // Given — the customer's first payment's event held the row while the grant waited
        var account = await SeedAsync();
        var locks = new InMemoryInvariantLocks
        {
            OnAccountLock = () =>
            {
                account.Status = CustomerAccountStatuses.Active;
                account.PlanId = Plan.StarterId;
                account.BillingSubscriptionId = "sub_new";
                account.BillingProvider = Configured;
                return Task.CompletedTask;
            }
        };

        // When
        var output = await Handler(locks: locks).HandleAsync(Command(account));

        // Then
        Assert.Equal([CustomerAccountMessages.HasLiveSubscription], output.Errors);
        Assert.Equal(Plan.StarterId, account.PlanId);
        Assert.False(account.IsComplimentary);
    }

    // Ruling AC: a subscription only the configured provider can be asked about blocks a grant. One another provider
    // holds — a retired one, or any while billing is off — can't be canceled through Heimdall, so it doesn't block: the
    // grant goes ahead, keeps the id (the operator's only record of it), and a Warning tells the operator to cancel it
    // there by hand.
    [UnitTheory]
    [InlineData(true, "retired")]
    [InlineData(false, "fake")]
    public async Task GivenASubscriptionNotAtTheConfiguredProvider_WhenGranting_ThenGrantedWithAWarning(
        bool billingOn, string provider)
    {
        // Given
        var account = await SeedAsync(x =>
        {
            x.Status = CustomerAccountStatuses.PastDue;
            x.PlanId = Plan.GrowthId;
            x.BillingSubscriptionId = "sub_elsewhere";
            x.BillingProvider = provider;
        });
        var transactions = new InMemoryWriteTransactions();

        // When
        var output = await Handler(transactions, billingOn: billingOn).HandleAsync(Command(account));

        // Then — granted, the id kept, and the operator told where to cancel it
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Equal(1, transactions.Committed);
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.True(account.IsComplimentary);
        Assert.Equal("sub_elsewhere", account.BillingSubscriptionId);
        Assert.Equal(provider, account.BillingProvider);
        var warning = Assert.Single(_logs.Entries, x => x.Level == LogLevel.Warning);
        Assert.Contains(account.PublicId.ToString(), warning.Text);
        Assert.Contains("sub_elsewhere", warning.Text);
        Assert.Contains(provider, warning.Text);
        Assert.Contains("billing is off, or that provider isn't configured", warning.Text);
    }

    // A refusal or a failed write grants nothing, so it has nothing to warn of: the Warning is only for a grant made.
    [UnitTheory]
    [InlineData("liveSubscription")]
    [InlineData("frozen")]
    [InlineData("failedUpdate")]
    public async Task GivenAGrantNotMade_WhenGranting_ThenNoWarning(string why)
    {
        // Given — a subscription at the configured provider (the 409), or a retired provider's on an account whose
        // holder is deleted, or whose write fails
        var account = await SeedAsync(x =>
        {
            x.Status = CustomerAccountStatuses.PastDue;
            x.PlanId = Plan.GrowthId;
            x.BillingSubscriptionId = "sub_elsewhere";
            x.BillingProvider = why == "liveSubscription" ? Configured : "retired";
            x.Person!.IsDeleted = why == "frozen";
        });
        var accounts = new ScriptedRepository<CustomerAccount, long>(_accounts)
        {
            UpdateError = why == "failedUpdate" ? "The write failed." : null
        };

        // When
        var output = await Handler(accounts: accounts).HandleAsync(Command(account));

        // Then
        Assert.False(output.Success);
        Assert.Equal(
            why switch
            {
                "liveSubscription" => CustomerAccountMessages.HasLiveSubscription,
                "frozen" => CustomerAccountMessages.AccountFrozen,
                _ => "The write failed."
            },
            Assert.Single(output.Errors));
        Assert.DoesNotContain(_logs.Entries, x => x.Level >= LogLevel.Warning);
    }

    [UnitFact]
    public async Task GivenTheAccountDeletedRightAfterTheCommit_WhenGranting_ThenAccountNotFound()
    {
        // Given — the holder's deletion removed the account between the grant's commit and its answer
        var account = await SeedAsync();
        var accounts = new ScriptedRepository<CustomerAccount, long>(_accounts)
        {
            AfterUpdate = async x => await _accounts.DeleteAsync(x)
        };

        // When
        var output = await Handler(accounts: accounts).HandleAsync(Command(account));

        // Then — answered as not found, not thrown
        Assert.Equal([CustomerAccountMessages.AccountNotFound], output.Errors);
    }

    [UnitFact]
    public async Task GivenNoSubscription_WhenGranting_ThenNoWarning()
    {
        // Given
        var account = await SeedAsync();

        // When
        var output = await Handler().HandleAsync(Command(account));

        // Then
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.DoesNotContain(_logs.Entries, x => x.Level >= LogLevel.Warning);
    }

    [UnitFact]
    public async Task GivenAnUnknownAccount_WhenGranting_ThenAccountNotFoundAndNothingLocked()
    {
        // Given
        var locks = new InMemoryInvariantLocks();
        var transactions = new InMemoryWriteTransactions();

        // When
        var output = await Handler(transactions, locks).HandleAsync(
            new GrantComplimentaryPlanCommand { AccountId = Guid.NewGuid(), Plan = "scale" });

        // Then
        Assert.Equal([CustomerAccountMessages.AccountNotFound], output.Errors);
        Assert.Empty(locks.AccountLocks);
        Assert.Equal(0, transactions.Committed);
    }
}
