using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>
///     A session of the test's own that holds a row. In <c>DeadlockVictimTests</c> it is the other writer of a
///     deadlock: a transaction that took its rows in another order than <c>IScopeCascades</c>' would, and then asks
///     for what a request holds. Its own deadlock check never runs within a test, so it is the request PostgreSQL
///     ends. In <c>LockOrderTests</c> it only holds one row a request reaches in the middle of a command, and lets
///     it go (<see cref="LockWaits.OverlapAtHeldRowAsync" />, #392). In <c>UniformResendAnswerTests</c> three of
///     them are the other sides of a ring (#412).
/// </summary>
public sealed class OtherWriter(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
{
    public int Pid => connection.ProcessID;

    /// <summary>
    ///     Opens the session and locks the rows of <c>heimdall.<paramref name="table" /></c> whose
    ///     <paramref name="column" /> is <paramref name="id" />, <c>FOR UPDATE</c> unless another
    ///     <paramref name="strength" /> is given: <c>FOR SHARE</c> lets two sessions hold one row together.
    /// </summary>
    public static async Task<OtherWriter> HoldingAsync(
        PostgresFixture db, string table, object id, string column = "id", string strength = "FOR UPDATE")
    {
        var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        var writer = new OtherWriter(connection, await connection.BeginTransactionAsync());

        await writer.ExecuteAsync("SET LOCAL deadlock_timeout = '10min'", CancellationToken.None);
        await writer.AskAsync($"SELECT 1 FROM heimdall.{table} WHERE {column} = @id {strength}", id);

        return writer;
    }

    /// <summary>
    ///     Runs a lock statement with one parameter, <c>@id</c>; the task ends when the lock is granted, or, when
    ///     <paramref name="cancellationToken" /> is cancelled first, with the wait given up: the session's
    ///     transaction is then failed, and can only be rolled back.
    /// </summary>
    public Task AskAsync(string sql, object id, CancellationToken cancellationToken = default) =>
        ExecuteAsync(sql, cancellationToken, new NpgsqlParameter("id", id));

    public Task RollbackAsync() => transaction.RollbackAsync();

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken, params NpgsqlParameter[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync();
        await connection.DisposeAsync();
    }
}
