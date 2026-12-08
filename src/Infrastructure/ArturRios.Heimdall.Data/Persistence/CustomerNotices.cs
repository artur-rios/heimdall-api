using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Data.Persistence;

/// <summary>
///     <see cref="ICustomerNotices" /> on PostgreSQL: one <c>INSERT … ON CONFLICT (customer_account_id, kind,
///     cycle_key) DO NOTHING</c>, whose affected-row count is the answer: one when this call took the row, none when
///     the notice was already recorded. A competing insert of the same notice waits for the first to commit and then
///     does nothing, so exactly one of any number takes it. The statement runs on the context's connection, so it
///     joins the transaction the context has open.
/// </summary>
public sealed class CustomerNotices(AppDbContext context) : ICustomerNotices
{
    public async Task<bool> TryRecordAsync(
        long customerAccountId, CustomerNoticeKinds kind, DateTime cycleKey, DateTime sentAt)
    {
        // The table and column names come from the model, never from input, so building them into the SQL is
        // safe; the values stay parameters.
        var entity = context.Model.FindEntityType(typeof(CustomerNotice))!;
        var table = entity.GetSchemaQualifiedTableName();
        var accountColumn = Column(nameof(CustomerNotice.CustomerAccountId));
        var kindColumn = Column(nameof(CustomerNotice.Kind));
        var cycleColumn = Column(nameof(CustomerNotice.CycleKey));
        var sentColumn = Column(nameof(CustomerNotice.SentAt));

        var sql =
            $$"""
              INSERT INTO {{table}} ({{accountColumn}}, {{kindColumn}}, {{cycleColumn}}, {{sentColumn}})
              VALUES ({0}, {1}, {2}, {3})
              ON CONFLICT ({{accountColumn}}, {{kindColumn}}, {{cycleColumn}}) DO NOTHING
              """;

        return await context.Database.ExecuteSqlRawAsync(sql, customerAccountId, (int)kind, cycleKey, sentAt) == 1;

        string Column(string property) =>
            entity.FindProperty(property)!.GetColumnName();
    }
}
