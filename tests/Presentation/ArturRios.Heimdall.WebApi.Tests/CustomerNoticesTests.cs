using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for recording a customer notice once (stage 2c) against PostgreSQL: one
// INSERT … ON CONFLICT … DO NOTHING, so the database decides who takes the row.
[Collection(nameof(FunctionalCollection))]
public class CustomerNoticesTests(PostgresFixture db)
{
    private static readonly DateTime s_cycle = new(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);

    private async Task<long> SeedAccountAsync()
    {
        var holder = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await using var context = db.CreateContext();
        var account = new CustomerAccount { PersonId = holder.Id, PlanId = 1, Status = CustomerAccountStatuses.Active };
        context.CustomerAccounts.Add(account);
        await context.SaveChangesAsync();

        return account.Id;
    }

    private async Task<bool> RecordAsync(long accountId, CustomerNoticeKinds kind, DateTime cycle)
    {
        await using var context = db.CreateContext();

        return await new CustomerNotices(context).TryRecordAsync(accountId, kind, cycle, DateTime.UtcNow);
    }

    private async Task<int> CountAsync(long accountId)
    {
        await using var context = db.CreateContext();

        return await context.CustomerNotices.CountAsync(x => x.CustomerAccountId == accountId);
    }

    [FunctionalFact]
    public async Task GivenANotice_WhenRecordedTwice_ThenOnlyTheFirstTakes()
    {
        var account = await SeedAccountAsync();

        var first = await RecordAsync(account, CustomerNoticeKinds.GraceStarted, s_cycle);
        var second = await RecordAsync(account, CustomerNoticeKinds.GraceStarted, s_cycle);

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(1, await CountAsync(account));
    }

    [FunctionalFact]
    public async Task GivenANotice_WhenAnotherKindOrCycleIsRecorded_ThenEachTakes()
    {
        var account = await SeedAccountAsync();
        await RecordAsync(account, CustomerNoticeKinds.GraceStarted, s_cycle);

        Assert.True(await RecordAsync(account, CustomerNoticeKinds.Suspended, s_cycle));
        Assert.True(await RecordAsync(account, CustomerNoticeKinds.GraceStarted, s_cycle.AddDays(30)));
        Assert.Equal(3, await CountAsync(account));
    }

    [FunctionalFact]
    public async Task GivenAnOpenTransaction_WhenRecordedAndRolledBack_ThenNothingIsKept()
    {
        var account = await SeedAccountAsync();

        await using (var context = db.CreateContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            Assert.True(await new CustomerNotices(context).TryRecordAsync(
                account, CustomerNoticeKinds.PlanFull, s_cycle, DateTime.UtcNow));
            await transaction.RollbackAsync();
        }

        Assert.Equal(0, await CountAsync(account));
        Assert.True(await RecordAsync(account, CustomerNoticeKinds.PlanFull, s_cycle));
    }

    [FunctionalFact]
    public async Task GivenTwoRecordsAtOnce_WhenRacing_ThenExactlyOneTakes()
    {
        var account = await SeedAccountAsync();
        var services = new ServiceCollection();
        services.AddScoped(_ => db.CreateContext());
        services.AddScoped<ICustomerNotices, CustomerNotices>();
        await using var provider = services.BuildServiceProvider();

        async Task<bool> TryAsync()
        {
            await using var scope = provider.CreateAsyncScope();

            return await scope.ServiceProvider.GetRequiredService<ICustomerNotices>()
                .TryRecordAsync(account, CustomerNoticeKinds.GraceStarted, s_cycle, DateTime.UtcNow);
        }

        var results = await Task.WhenAll(TryAsync(), TryAsync());

        Assert.Single(results, taken => taken);
        Assert.Equal(1, await CountAsync(account));
    }
}
