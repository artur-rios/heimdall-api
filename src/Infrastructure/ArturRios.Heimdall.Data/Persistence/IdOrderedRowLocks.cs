using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Data.Configuration;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Data.Persistence;

/// <summary>
///     The lock that gives several rows of one table one order: <c>SELECT … WHERE … ORDER BY id FOR UPDATE</c>,
///     one statement, which sorts the rows and then locks them one after another, in ascending id order
///     (<c>IScopeCascades</c>, #383, #392). A transaction that takes every row of the table it will write this
///     way, before the first statement that writes one, holds none of them while it waits for another: the
///     statements that follow find their rows held, in whatever order they scan.
/// </summary>
internal static class IdOrderedRowLocks
{
    /// <summary>
    ///     Locks the rows of <typeparamref name="T" /> that match, in ascending id order.
    /// </summary>
    /// <param name="context">The context whose open transaction holds the locks.</param>
    /// <param name="condition">
    ///     The SQL condition on the rows, built from the names <see cref="Names" /> reads from the model, never
    ///     from input, with <c>{0}</c>, <c>{1}</c>… where <paramref name="parameters" /> go.
    /// </param>
    /// <param name="parameters">The values, which stay parameters: one array each.</param>
    /// <exception cref="InvalidOperationException">
    ///     No transaction is open: the locks would end with the statement.
    /// </exception>
    public static async Task TakeAsync<T>(AppDbContext context, string condition, params object[] parameters)
        where T : Entity<long>
    {
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Rows are locked in id order inside the transaction that then writes them; outside one the locks end with the statement.");
        }

        var names = new Names(context);
        var sql = $"SELECT 1 FROM {names.Table<T>()} WHERE {condition} ORDER BY {names.Column<T>(nameof(Entity<long>.Id))} FOR UPDATE";

        await context.Database.ExecuteSqlRawAsync(sql, parameters);
    }

    /// <summary>The names of tables and columns as the model maps them: what a lock's condition is built from.</summary>
    public sealed class Names(AppDbContext context)
    {
        public string Table<T>() => context.Model.FindEntityType(typeof(T))!.GetSchemaQualifiedTableName()!;

        public string Column<T>(string property) =>
            context.Model.FindEntityType(typeof(T))!.FindProperty(property)!.GetColumnName();
    }
}
