using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     The rules the database holds for billing, against real PostgreSQL: a provider's subscription pays for one
///     account, an event is recorded once per provider, and an event outlives its account.
/// </summary>
[Collection(nameof(FunctionalCollection))]
public class BillingSchemaTests(PostgresFixture db)
{
    private const string UniqueViolation = "23505";

    private static string Unique() => Guid.NewGuid().ToString("N");

    private async Task<CustomerAccount> SeedAccountAsync(string? subscriptionId = null)
    {
        var holder = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await using var context = db.CreateContext();
        var account = new CustomerAccount
        {
            PersonId = holder.Id,
            PlanId = 1,
            Status = CustomerAccountStatuses.Active,
            BillingSubscriptionId = subscriptionId
        };
        context.CustomerAccounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    private static BillingEvent Event(string provider, string eventId, long? accountId = null) => new()
    {
        Provider = provider,
        ProviderEventId = eventId,
        EventType = "subscription.updated",
        OccurredAt = DateTime.UtcNow,
        ReceivedAt = DateTime.UtcNow,
        CustomerAccountId = accountId
    };

    private async Task SaveAsync(BillingEvent billingEvent)
    {
        await using var context = db.CreateContext();
        context.BillingEvents.Add(billingEvent);
        await context.SaveChangesAsync();
    }

    private static PostgresException Refusal(Exception? failure) =>
        Assert.IsType<PostgresException>(Assert.IsType<DbUpdateException>(failure).InnerException);

    private sealed record ColumnShape(string DataType, int? Length, string Nullable);

    [FunctionalFact]
    public async Task GivenTheSchema_WhenTheAccountsBillingProviderIsRead_ThenItIsAnOptionalShortText()
    {
        // Given / When — the provider that gave an account's billing ids is stored beside them
        await using var context = db.CreateContext();
        var column = await context.Database.SqlQueryRaw<ColumnShape>(
                """
                SELECT data_type, character_maximum_length::int AS length, is_nullable AS nullable
                FROM information_schema.columns
                WHERE table_schema = 'heimdall' AND table_name = 'customer_account' AND column_name = 'billing_provider'
                """)
            .SingleOrDefaultAsync();

        // Then
        Assert.NotNull(column);
        Assert.Equal("character varying", column.DataType);
        Assert.Equal(32, column.Length);
        Assert.Equal("YES", column.Nullable);
    }

    [FunctionalFact]
    public async Task GivenTwoAccounts_WhenBothTakeTheSameSubscriptionId_ThenTheSecondFails()
    {
        // Given
        var subscription = $"sub_{Unique()}";
        await SeedAccountAsync(subscription);
        var second = await SeedAccountAsync();

        // When
        await using var context = db.CreateContext();
        var tracked = await context.CustomerAccounts.SingleAsync(x => x.Id == second.Id);
        tracked.BillingSubscriptionId = subscription;
        var failure = await Record.ExceptionAsync(() => context.SaveChangesAsync());

        // Then
        Assert.Equal(UniqueViolation, Refusal(failure).SqlState);
    }

    [FunctionalFact]
    public async Task GivenABillingEvent_WhenTheSameProviderAndEventIdAreInsertedAgain_ThenItFails()
    {
        // Given
        var eventId = $"evt_{Unique()}";
        await SaveAsync(Event("acme", eventId));

        // When
        var failure = await Record.ExceptionAsync(() => SaveAsync(Event("acme", eventId)));

        // Then
        Assert.Equal(UniqueViolation, Refusal(failure).SqlState);
    }

    [FunctionalFact]
    public async Task GivenTwoProviders_WhenTheyShareAnEventId_ThenBothAreStored()
    {
        // Given
        var eventId = $"evt_{Unique()}";

        // When
        await SaveAsync(Event("acme", eventId));
        await SaveAsync(Event("globex", eventId));

        // Then
        await using var context = db.CreateContext();
        Assert.Equal(2, await context.BillingEvents.CountAsync(x => x.ProviderEventId == eventId));
    }

    [FunctionalFact]
    public async Task GivenAnAccountWithEvents_WhenTheAccountIsDeleted_ThenItsEventsRemainWithoutIt()
    {
        // Given
        var account = await SeedAccountAsync();
        var eventId = $"evt_{Unique()}";
        await SaveAsync(Event("acme", eventId, account.Id));

        // When
        await using (var context = db.CreateContext())
        {
            await context.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteDeleteAsync();
        }

        // Then
        await using var check = db.CreateContext();
        var stored = await check.BillingEvents.AsNoTracking().SingleAsync(x => x.ProviderEventId == eventId);
        Assert.Null(stored.CustomerAccountId);
    }
}
