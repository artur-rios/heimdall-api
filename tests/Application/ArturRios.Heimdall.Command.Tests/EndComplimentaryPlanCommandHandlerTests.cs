using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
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

// Unit tests for EndComplimentaryPlanCommandHandler (UC-80): ending a grant takes the account's row lock in its own
// transaction and decides on what it reads under it (G1). The lock itself, against PostgreSQL, is proven by
// CustomerAccountControllerTests; the other flows too.
public class EndComplimentaryPlanCommandHandlerTests
{
    private static readonly DateTime s_now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private readonly AsyncFakeRepository<CustomerAccount, long> _accounts = new();

    private EndComplimentaryPlanCommandHandler Handler(
        InMemoryWriteTransactions? transactions = null, InMemoryInvariantLocks? locks = null,
        IAsyncRepository<CustomerAccount, long>? accounts = null)
    {
        var limits = new Mock<ICustomerLimits>();
        limits.Setup(x => x.UsageAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerUsage(0, 0));
        var billing = new BillingOptions();

        return new EndComplimentaryPlanCommandHandler(
            accounts ?? _accounts,
            new CustomerAccountViews(_accounts, limits.Object, billing, new NullBillingProvider()),
            billing,
            new FixedClock(s_now),
            transactions ?? InMemoryWriteTransactions.Instance,
            locks ?? InMemoryInvariantLocks.Instance);
    }

    private async Task<CustomerAccount> SeedGrantAsync()
    {
        var account = new CustomerAccount
        {
            PublicId = Guid.NewGuid(),
            Person = new Person { PublicId = Guid.NewGuid(), Name = "Ada", Email = "ada@test.local" },
            PersonId = Random.Shared.NextInt64(1, long.MaxValue),
            PlanId = Plan.GrowthId,
            Status = CustomerAccountStatuses.Active,
            IsComplimentary = true,
            CreatedAt = s_now.AddDays(-30)
        };
        await _accounts.CreateAsync(account);

        return account;
    }

    [UnitFact]
    public async Task GivenAGrant_WhenEndingIt_ThenItsRowIsLockedInATransactionThatCommits()
    {
        // Given
        var account = await SeedGrantAsync();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks();

        // When
        var output = await Handler(transactions, locks).HandleAsync(
            new EndComplimentaryPlanCommand { AccountId = account.PublicId });

        // Then
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Equal([account.Id], locks.AccountLocks);
        Assert.Equal(1, transactions.Begun);
        Assert.Equal(1, transactions.Committed);
        Assert.Equal(CustomerAccountStatuses.PastDue, account.Status);
    }

    [UnitFact]
    public async Task GivenTheGrantEndedByThePassWhileTheLockWasAwaited_WhenEndingIt_ThenNoComplimentaryPlan()
    {
        // Given — the billing pass ended the lapsed grant, starting its grace, while this request waited for the row
        var account = await SeedGrantAsync();
        var passGrace = s_now.AddDays(10);
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks
        {
            OnAccountLock = () =>
            {
                account.EndGrant(s_now.AddDays(-4), TimeSpan.FromDays(14));
                return Task.CompletedTask;
            }
        };

        // When
        var output = await Handler(transactions, locks).HandleAsync(
            new EndComplimentaryPlanCommand { AccountId = account.PublicId });

        // Then — the pass's grace stands
        Assert.Equal([CustomerAccountMessages.NoComplimentaryPlan], output.Errors);
        Assert.Equal(passGrace, account.GraceEndsAt);
        Assert.Equal(0, transactions.Committed);
        Assert.Equal(1, transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenTheAccountDeletedRightAfterTheCommit_WhenEndingIt_ThenAccountNotFound()
    {
        // Given — the holder's deletion removed the account between the end's commit and its answer
        var account = await SeedGrantAsync();
        var accounts = new ScriptedRepository<CustomerAccount, long>(_accounts)
        {
            AfterUpdate = async x => await _accounts.DeleteAsync(x)
        };

        // When
        var output = await Handler(accounts: accounts).HandleAsync(
            new EndComplimentaryPlanCommand { AccountId = account.PublicId });

        // Then — answered as not found, not thrown
        Assert.Equal([CustomerAccountMessages.AccountNotFound], output.Errors);
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
