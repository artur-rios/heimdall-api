using ArturRios.Heimdall.Command.Billing;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace ArturRios.Heimdall.Data.Persistence;

/// <summary>
///     <see cref="IBillingEventLedger" /> on PostgreSQL: one transaction that locks the account's row, records the
///     event with <c>INSERT … ON CONFLICT DO NOTHING</c>, and applies it only when it is the newest the account has
///     seen and names no subscription another account holds.
/// </summary>
/// <remarks>
///     <para>
///         The provider promises neither order nor a single delivery, and may send two events for one account at
///         once. Read, decide and write would race: two events could both read the account before either wrote, and
///         an older past-due event could then overwrite a newer activation. <c>SELECT … FOR UPDATE</c> on the
///         account's row makes the second event wait until the first commits, and then read the
///         <c>LastBillingEventAt</c> the first wrote (AF-79k). Events for other accounts are not blocked.
///     </para>
///     <para>
///         The event is recorded after the lock, so a redelivery of an event for a known account waits for the
///         first delivery and then meets the unique index on <c>(provider, provider_event_id)</c>: the insert does
///         nothing and the redelivery is answered as a duplicate, never applied twice (AF-79e). For an unknown
///         account there is no row to lock, and the unique index alone makes the second insert wait and do nothing.
///     </para>
/// </remarks>
public sealed class BillingEventLedger(AppDbContext context, TimeProvider timeProvider, ILogger<BillingEventLedger> logger)
    : IBillingEventLedger
{
    public async Task<LedgerResult> RecordAsync(
        string provider, BillingProviderEvent providerEvent, Func<CustomerAccount, bool> apply, CancellationToken ct)
    {
        var occurredAt = Utc(providerEvent.OccurredAt);
        var subscription = providerEvent.Subscription;
        var strategy = context.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            // A retried attempt starts from what is stored, never from what a failed attempt changed.
            foreach (var entry in context.ChangeTracker.Entries<CustomerAccount>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            await using var transaction = await context.Database.BeginTransactionAsync(ct);

            var account = await LockAccountAsync(provider, subscription, ct);
            var eventId = await InsertAsync(provider, providerEvent, occurredAt, account?.Id, ct);

            if (eventId is null)
            {
                await transaction.RollbackAsync(ct);
                Forget(account);

                return new LedgerResult(LedgerOutcomes.Duplicate, account?.PublicId, null, null);
            }

            if (account is null)
            {
                await transaction.CommitAsync(ct);

                return new LedgerResult(LedgerOutcomes.UnknownAccount, null, null, null);
            }

            if (account.LastBillingEventAt is { } last && occurredAt < last)
            {
                logger.LogWarning(
                    "A {Provider} event {EventId} ({EventType}) is older than the newest applied to account {AccountId}: recorded, not applied.",
                    provider, providerEvent.EventId, providerEvent.EventType, account.PublicId);

                return await NotAppliedAsync(transaction, account, ct);
            }

            // Only this provider's ids: another provider's id that happens to match names nothing of this one's.
            if (subscription is not null
                && account.BillingSubscriptionIdAt(provider) != subscription.Id
                && await context.CustomerAccounts.AnyAsync(
                    x => x.Id != account.Id && x.BillingSubscriptionId == subscription.Id && x.BillingProvider == provider,
                    ct))
            {
                logger.LogWarning(
                    "A {Provider} event {EventId} ({EventType}) names a subscription another account holds, not account {AccountId}'s: recorded, not applied.",
                    provider, providerEvent.EventId, providerEvent.EventType, account.PublicId);

                return await NotAppliedAsync(transaction, account, ct);
            }

            var from = account.Status;

            if (!apply(account))
            {
                return await NotAppliedAsync(transaction, account, ct);
            }

            account.LastBillingEventAt = occurredAt;
            account.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
            await context.SaveChangesAsync(ct);
            await context.BillingEvents
                .Where(x => x.Id == eventId.Value)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Applied, true), ct);
            await transaction.CommitAsync(ct);

            return new LedgerResult(LedgerOutcomes.Applied, account.PublicId, from, account.Status);
        });
    }

    /// <summary>
    ///     Finds the account by the public id the event carries, else by its subscription id as this provider gave it,
    ///     and locks its row until the transaction ends. Null when neither matches, or the event names no subscription.
    /// </summary>
    private async Task<CustomerAccount?> LockAccountAsync(
        string provider, ProviderSubscription? subscription, CancellationToken ct)
    {
        if (subscription is null)
        {
            return null;
        }

        // Table and column names come from the model, never from input, so building them into the SQL is safe; the
        // values stay parameters.
        var accountType = context.Model.FindEntityType(typeof(CustomerAccount))!;
        var table = accountType.GetSchemaQualifiedTableName();
        var id = Column(accountType, nameof(CustomerAccount.Id));

        long? accountId = null;

        if (subscription.AccountId is { } publicId)
        {
            var byPublicId = Column(accountType, nameof(CustomerAccount.PublicId));
            accountId = await LockAsync(
                $$"""SELECT {{id}} AS "Value" FROM {{table}} WHERE {{byPublicId}} = {0} FOR UPDATE""", ct, publicId);
        }

        if (accountId is null)
        {
            var bySubscription = Column(accountType, nameof(CustomerAccount.BillingSubscriptionId));
            var byProvider = Column(accountType, nameof(CustomerAccount.BillingProvider));
            accountId = await LockAsync(
                $$"""SELECT {{id}} AS "Value" FROM {{table}} WHERE {{bySubscription}} = {0} AND {{byProvider}} = {1} FOR UPDATE""",
                ct, subscription.Id, provider);
        }

        return accountId is null ? null : await context.CustomerAccounts.SingleAsync(x => x.Id == accountId.Value, ct);
    }

    private async Task<long?> LockAsync(string sql, CancellationToken ct, params object[] values)
    {
        var rows = await context.Database.SqlQueryRaw<long>(sql, values).ToListAsync(ct);

        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>Records the event, not yet applied; returns its id, or null when it was already recorded.</summary>
    private async Task<long?> InsertAsync(
        string provider, BillingProviderEvent providerEvent, DateTime occurredAt, long? accountId, CancellationToken ct)
    {
        var eventType = context.Model.FindEntityType(typeof(BillingEvent))!;
        var table = eventType.GetSchemaQualifiedTableName();
        var providerColumn = Column(eventType, nameof(BillingEvent.Provider));
        var providerEventId = Column(eventType, nameof(BillingEvent.ProviderEventId));

        var sql = $$"""
            INSERT INTO {{table}} ({{providerColumn}}, {{providerEventId}}, {{Column(eventType, nameof(BillingEvent.EventType))}},
                {{Column(eventType, nameof(BillingEvent.OccurredAt))}}, {{Column(eventType, nameof(BillingEvent.ReceivedAt))}},
                {{Column(eventType, nameof(BillingEvent.CustomerAccountId))}}, {{Column(eventType, nameof(BillingEvent.Applied))}})
            VALUES ({0}, {1}, {2}, {3}, {4}, {5}, false)
            ON CONFLICT ({{providerColumn}}, {{providerEventId}}) DO NOTHING
            RETURNING {{Column(eventType, nameof(BillingEvent.Id))}} AS "Value"
            """;
        var account = new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)accountId ?? DBNull.Value };
        var rows = await context.Database
            .SqlQueryRaw<long>(sql, provider, providerEvent.EventId, providerEvent.EventType, occurredAt,
                timeProvider.GetUtcNow().UtcDateTime, account)
            .ToListAsync(ct);

        return rows.Count == 0 ? null : rows[0];
    }

    private async Task<LedgerResult> NotAppliedAsync(
        IDbContextTransaction transaction, CustomerAccount account,
        CancellationToken ct)
    {
        // The event stays recorded; the account is left as stored, and nothing later saves what was read.
        await transaction.CommitAsync(ct);
        Forget(account);

        return new LedgerResult(LedgerOutcomes.NotApplied, account.PublicId, null, null);
    }

    private void Forget(CustomerAccount? account)
    {
        if (account is not null)
        {
            context.Entry(account).State = EntityState.Detached;
        }
    }

    private static string Column(IEntityType type, string property) => type.FindProperty(property)!.GetColumnName();

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
