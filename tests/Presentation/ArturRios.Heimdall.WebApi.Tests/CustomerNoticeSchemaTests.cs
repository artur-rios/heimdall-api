using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     The rules the database holds for customer notices, against real PostgreSQL: a notice is recorded once per
///     account, kind and cycle, and goes with its account.
/// </summary>
[Collection(nameof(FunctionalCollection))]
public class CustomerNoticeSchemaTests(PostgresFixture db)
{
    private const string UniqueViolation = "23505";

    private static readonly DateTime s_cycle = new(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);

    private async Task<CustomerAccount> SeedAccountAsync()
    {
        var holder = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await using var context = db.CreateContext();
        var account = new CustomerAccount { PersonId = holder.Id, PlanId = 1, Status = CustomerAccountStatuses.Active };
        context.CustomerAccounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    private async Task SaveAsync(long accountId, CustomerNoticeKinds kind = CustomerNoticeKinds.GraceStarted)
    {
        await using var context = db.CreateContext();
        context.CustomerNotices.Add(new CustomerNotice
        {
            CustomerAccountId = accountId,
            Kind = kind,
            CycleKey = s_cycle,
            SentAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
    }

    [FunctionalFact]
    public async Task GivenANotice_WhenTheSameAccountKindAndCycleAreInsertedAgain_ThenItFails()
    {
        // Given
        var account = await SeedAccountAsync();
        await SaveAsync(account.Id);

        // When
        var failure = await Record.ExceptionAsync(() => SaveAsync(account.Id));

        // Then
        var postgres = Assert.IsType<PostgresException>(Assert.IsType<DbUpdateException>(failure).InnerException);
        Assert.Equal(UniqueViolation, postgres.SqlState);
    }

    [FunctionalFact]
    public async Task GivenANotice_WhenAnotherKindIsInserted_ThenBothAreStored()
    {
        // Given
        var account = await SeedAccountAsync();
        await SaveAsync(account.Id);

        // When
        await SaveAsync(account.Id, CustomerNoticeKinds.GraceSevenDaysLeft);

        // Then
        await using var context = db.CreateContext();
        Assert.Equal(2, await context.CustomerNotices.CountAsync(x => x.CustomerAccountId == account.Id));
    }

    [FunctionalFact]
    public async Task GivenAnAccountWithNotices_WhenTheAccountIsDeleted_ThenItsNoticesGo()
    {
        // Given
        var account = await SeedAccountAsync();
        await SaveAsync(account.Id);

        // When
        await using (var context = db.CreateContext())
        {
            await context.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteDeleteAsync();
        }

        // Then
        await using var check = db.CreateContext();
        Assert.False(await check.CustomerNotices.AnyAsync(x => x.CustomerAccountId == account.Id));
    }
}
