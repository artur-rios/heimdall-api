using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Data.Persistence;

/// <summary>
///     <see cref="IPurgeBatches" /> as one statement: the rows are locked <c>FOR UPDATE SKIP LOCKED</c>, and
///     those that were locked are deleted.
/// </summary>
/// <remarks>
///     The lock is taken in a <c>WITH … AS MATERIALIZED</c> query, so it runs once and the delete joins its
///     result: a row reaches the delete only after this transaction locked it, and no other transaction can hold
///     a row this one has locked <c>FOR UPDATE</c>. No order is asked of the rows. An order is what keeps two
///     transactions that wait from waiting for each other, and this one does not wait.
/// </remarks>
public sealed class PurgeBatches(AppDbContext context) : IPurgeBatches
{
    public async Task<int> DeleteUnheldAsync<T, TKey>(IReadOnlyCollection<TKey> ids)
        where T : Entity<TKey>
        where TKey : IEquatable<TKey>
    {
        if (context.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException(
                "A purge batch is its own transaction: inside another, the rows it locks would stay held.");
        }

        if (ids.Count == 0)
        {
            return 0;
        }

        // The table and column names come from the model, never from input; the ids stay a parameter.
        var type = context.Model.FindEntityType(typeof(T))!;
        var table = type.GetSchemaQualifiedTableName();
        var id = type.FindProperty(nameof(Entity<TKey>.Id))!.GetColumnName();

        var sql = $$"""
                    WITH unheld AS MATERIALIZED (
                        SELECT {{id}} FROM {{table}} WHERE {{id}} = ANY({0}) FOR UPDATE SKIP LOCKED)
                    DELETE FROM {{table}} AS due USING unheld WHERE due.{{id}} = unheld.{{id}}
                    """;

        // One array parameter, whatever the key's type: an array of strings passed bare would be spread into one
        // parameter a string.
        object[] parameters = [ids.ToArray()];

        return await context.Database.ExecuteSqlRawAsync(sql, parameters);
    }
}
