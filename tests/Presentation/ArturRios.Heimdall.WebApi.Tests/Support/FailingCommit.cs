using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>
///     Fails the commit of one transaction, as a connection lost at that moment would: the first transaction
///     in which <paramref name="verb" /> (<c>UPDATE</c>, <c>INSERT</c>, <c>DELETE</c>) writes to the table
///     <c>heimdall.<paramref name="table" /></c> throws <see cref="InjectedDatabaseFault" /> when it is
///     committed, instead of reaching the database. Every other transaction of the host commits as usual, a
///     background pass's included, and so does a write of the table made outside a transaction, which has no
///     commit to fail.
/// </summary>
/// <param name="transient">
///     Whether the fault is one the provider reports as transient, as a connection lost or a database
///     restarting is. Without it, it is a fault nobody can act on.
/// </param>
/// <param name="sqlState">The SQLSTATE the fault carries, for the one the database ends a deadlock's victim with.</param>
/// <param name="applied">
///     Whether the database applies the commit before the fault is raised, as when the connection is lost after
///     the commit went through and before its answer arrived: the caller is told it failed, and the writes are
///     kept.
/// </param>
/// <remarks>
///     What <see cref="FailingCommand" /> is to a statement (#405). Unless <paramref name="applied" />, the
///     fault is raised before the commit is sent, so the database never sees it and rolls the transaction back
///     when it is disposed: what the test observes afterwards is what the code under test did once its last
///     write had gone through and its commit had not.
/// </remarks>
public sealed class FailingCommit(
    string verb, string table, bool transient = true, string? sqlState = null, bool applied = false)
    : DbCommandInterceptor, IDbTransactionInterceptor
{
    private readonly Regex _target = new(
        $@"^{Regex.Escape(verb)}\s+(INTO\s+|FROM\s+)?heimdall\.{Regex.Escape(table)}\b", RegexOptions.IgnoreCase);
    private DbTransaction? _marked;

    /// <summary>Whether the fault was raised: a test asserts it, so it cannot pass by missing its target.</summary>
    public bool Fired { get; private set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        MarkIfTargeted(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        MarkIfTargeted(command);
        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (applied || Fired || !ReferenceEquals(transaction, _marked))
        {
            return ValueTask.FromResult(result);
        }

        Fired = true;
        throw new InjectedDatabaseFault(transient, sqlState);
    }

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (!applied || Fired || !ReferenceEquals(transaction, _marked))
        {
            return Task.CompletedTask;
        }

        Fired = true;
        throw new InjectedDatabaseFault(transient, sqlState);
    }

    private void MarkIfTargeted(DbCommand command)
    {
        if (!Fired && command.Transaction is { } transaction && _target.IsMatch(command.CommandText.TrimStart()))
        {
            _marked ??= transaction;
        }
    }
}
