using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>
///     What a concurrency test needs to know about a second request while the first is held
///     (<see cref="PauseBefore" />): which server process its context talks to, and when that process is
///     waiting on a lock.
/// </summary>
public static class LockWaits
{
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Opens the context's connection, which it then keeps for every command, and returns its server
    ///     process id.
    /// </summary>
    public static async Task<int> OpenAndGetPidAsync(AppDbContext context)
    {
        await context.Database.OpenConnectionAsync();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT pg_backend_pid()";
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>
    ///     Waits until the server process <paramref name="pid" /> is waiting on a lock — a row lock or an
    ///     advisory one — or until <paramref name="request" /> has finished without needing to. Watches,
    ///     rather than sleeps a guess: <c>pg_stat_activity</c> says when the process is blocked.
    /// </summary>
    /// <returns>Whether the process was seen blocked.</returns>
    public static async Task<bool> WaitUntilBlockedOrDoneAsync(PostgresFixture db, int pid, Task request)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        var deadline = DateTime.UtcNow + s_bound;

        while (!request.IsCompleted)
        {
            await using var command = new NpgsqlCommand(
                "SELECT wait_event_type FROM pg_stat_activity WHERE pid = @pid", connection);
            command.Parameters.AddWithValue("pid", pid);

            if (await command.ExecuteScalarAsync() is "Lock")
            {
                return true;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Process {pid} neither blocked on a lock nor finished.");
            }

            await Task.Delay(20);
        }

        return false;
    }

    /// <summary>
    ///     Runs <paramref name="first" /> until <paramref name="hold" /> holds it, starts <paramref name="second" />
    ///     and waits until the database reports it blocked on a lock (or it finished), then lets the first go and
    ///     waits for both. A deadlock surfaces here: as the exception of whichever PostgreSQL ended.
    /// </summary>
    /// <returns>Both results, and whether the second was seen blocked on a lock.</returns>
    public static async Task<(TFirst First, TSecond Second, bool Blocked)> OverlapAsync<TFirst, TSecond>(
        PostgresFixture db, PauseAfter hold, Func<Task<TFirst>> first, AppDbContext secondContext,
        Func<Task<TSecond>> second)
    {
        var secondPid = await OpenAndGetPidAsync(secondContext);
        var firstRun = first();

        // Either the hold is reached, or the first request ended early, which the awaits below report.
        await Task.WhenAny(hold.Reached, firstRun).WaitAsync(s_bound);

        var secondRun = second();
        var blocked = await WaitUntilBlockedOrDoneAsync(db, secondPid, secondRun);
        hold.Resume();

        // Both are awaited before either result is read, so neither is left running on a context being disposed.
        await Task.WhenAll(firstRun, secondRun);

        return (await firstRun, await secondRun, blocked);
    }

    /// <summary>
    ///     The overlap of two requests of which the first takes several rows in one command — a save of several
    ///     rows, which no interceptor can hold between two of them (#392). <paramref name="holder" /> holds a row
    ///     the first reaches after another: the first runs until the database reports it waiting there, holding
    ///     what it took before; the second is started and waited for until it is blocked too, or done; then the
    ///     row is let go, and both are waited for. Both requests are real: the test only times them. A deadlock
    ///     surfaces here, as the exception of whichever PostgreSQL ended, or in that request's result.
    /// </summary>
    /// <returns>Both results, and whether the second was seen blocked on a lock.</returns>
    public static async Task<(TFirst First, TSecond Second, bool Blocked)> OverlapAtHeldRowAsync<TFirst, TSecond>(
        PostgresFixture db, OtherWriter holder, AppDbContext firstContext, Func<Task<TFirst>> first,
        AppDbContext secondContext, Func<Task<TSecond>> second)
    {
        var firstPid = await OpenAndGetPidAsync(firstContext);
        var secondPid = await OpenAndGetPidAsync(secondContext);
        var firstRun = first();

        if (!await WaitUntilBlockedOrDoneAsync(db, firstPid, firstRun))
        {
            await firstRun;

            throw new InvalidOperationException("The first request finished without waiting for the row held.");
        }

        var secondRun = second();
        var blocked = await WaitUntilBlockedOrDoneAsync(db, secondPid, secondRun);
        await holder.RollbackAsync();

        // Both are awaited before either result is read, so neither is left running on a context being disposed.
        await Task.WhenAll(firstRun, secondRun);

        return (await firstRun, await secondRun, blocked);
    }

    /// <summary>
    ///     The overlap of two requests beside a row <paramref name="holder" /> holds, where the first may pass the
    ///     row by and never wait, as the purge does (#392). The first runs until the database reports it waiting,
    ///     or it is done; the second is started and waited for the same way; then the row is let go, and both are
    ///     waited for. Both requests are real: the test only times them. A deadlock surfaces here, as the
    ///     exception of whichever PostgreSQL ended, or in that request's result.
    /// </summary>
    /// <returns>Both results, and whether each was seen blocked on a lock while the row was held.</returns>
    public static async Task<(TFirst First, TSecond Second, bool FirstWaited, bool SecondWaited)>
        OverlapBesideHeldRowAsync<TFirst, TSecond>(
            PostgresFixture db, OtherWriter holder, AppDbContext firstContext, Func<Task<TFirst>> first,
            AppDbContext secondContext, Func<Task<TSecond>> second)
    {
        var firstPid = await OpenAndGetPidAsync(firstContext);
        var secondPid = await OpenAndGetPidAsync(secondContext);
        var firstRun = first();
        var firstWaited = await WaitUntilBlockedOrDoneAsync(db, firstPid, firstRun);
        var secondRun = second();
        var secondWaited = await WaitUntilBlockedOrDoneAsync(db, secondPid, secondRun);
        await holder.RollbackAsync();

        // Both are awaited before either result is read, so neither is left running on a context being disposed.
        await Task.WhenAll(firstRun, secondRun);

        return (await firstRun, await secondRun, firstWaited, secondWaited);
    }

    /// <summary>
    ///     Holds the customer account's row lock, as the provider's webhook, the billing pass or a grant would, in a
    ///     transaction of the test's own, so a request that reaches its own lock of the row waits there. Answers the
    ///     holding session's process id too, so a wait can be told apart from another class's.
    /// </summary>
    public static async Task<(AppDbContext Context, IDbContextTransaction Transaction, int Pid)> HoldAccountLockAsync(
        PostgresFixture db, long accountId)
    {
        var context = db.CreateContext();
        var transaction = await context.Database.BeginTransactionAsync();
        await new InvariantLocks(context).LockCustomerAccountAsync(accountId);
        var pid = await context.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();

        return (context, transaction, pid);
    }

    /// <summary>
    ///     Waits until <paramref name="count" /> database sessions wait on <paramref name="holderPid" />'s locks, directly
    ///     or behind another session that does, watching <c>pg_blocking_pids</c> rather than sleeping a guess, so a lock
    ///     wait elsewhere in the shared database is never counted; fails if a run finishes first.
    /// </summary>
    public static async Task WaitForLockWaitersAsync(PostgresFixture db, int holderPid, int count, params Task[] runs)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();

        await Poll.UntilAsync(async () =>
        {
            if (runs.FirstOrDefault(run => run.IsCompleted) is { } finished)
            {
                await finished;

                throw new InvalidOperationException("A run finished before it waited on a lock.");
            }

            return await LockWaitersAsync(connection, holderPid) >= count;
        }, $"{count} sessions never waited on the holder's lock.");
    }

    /// <summary>
    ///     Waits until a database session waits on <paramref name="holderPid" />'s locks, counted as
    ///     <see cref="WaitForLockWaitersAsync" /> counts them, or until <paramref name="request" /> has finished
    ///     without needing to. What <see cref="WaitUntilBlockedOrDoneAsync" /> is for a request sent through HTTP,
    ///     whose own server process the test never sees: a test that must show what was left when the request
    ///     did not wait, and not only that it did not.
    /// </summary>
    /// <returns>Whether a session was seen waiting on the holder.</returns>
    public static async Task<bool> WaitForLockWaiterOrDoneAsync(PostgresFixture db, int holderPid, Task request)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        var deadline = DateTime.UtcNow + s_bound;

        while (!request.IsCompleted)
        {
            if (await LockWaitersAsync(connection, holderPid) >= 1)
            {
                return true;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"No session waited on process {holderPid}, and the request never finished.");
            }

            await Task.Delay(20);
        }

        return false;
    }

    /// <summary>
    ///     Waits until a session waits for <paramref name="first" /> or <paramref name="second" />, which share
    ///     one row a held <paramref name="request" /> asks for next, watching <c>pg_blocking_pids</c> rather than
    ///     sleeping a guess, and says which: a session that asks for a row two others share waits for them one
    ///     after the other, and which comes first is the database's to choose. What the ring of
    ///     <c>UniformResendAnswerTests</c> turns on (#412), and of any test that has PostgreSQL end a request
    ///     whose first lock statement holds nothing.
    /// </summary>
    /// <returns>The session waited for, and the other one.</returns>
    public static async Task<(OtherWriter WaitedFor, OtherWriter Other)> WaitedForAsync(
        PostgresFixture db, Task request, OtherWriter first, OtherWriter second)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        int? blocker = null;

        await Poll.UntilAsync(async () =>
        {
            if (request.IsCompleted)
            {
                throw new InvalidOperationException("The request ended without waiting for the row the two sessions share.");
            }

            await using var command = new NpgsqlCommand(
                """
                SELECT blocker FROM pg_stat_activity, unnest(pg_blocking_pids(pid)) AS blocker
                WHERE blocker = ANY(@holders) LIMIT 1
                """, connection);
            command.Parameters.AddWithValue("holders", new[] { first.Pid, second.Pid });
            blocker = await command.ExecuteScalarAsync() as int?;

            return blocker is not null;
        }, "The request never waited for a session that shares the row.");

        return blocker == first.Pid ? (first, second) : (second, first);
    }

    /// <summary>The sessions that wait on <paramref name="holderPid" />'s locks, directly or behind one that does.</summary>
    private static async Task<long> LockWaitersAsync(NpgsqlConnection connection, int holderPid)
    {
        await using var command = new NpgsqlCommand(
            """
            WITH RECURSIVE blocked(pid) AS (
                SELECT pid FROM pg_stat_activity WHERE @holder = ANY(pg_blocking_pids(pid))
                UNION
                SELECT waiting.pid FROM pg_stat_activity waiting
                JOIN blocked ON blocked.pid = ANY(pg_blocking_pids(waiting.pid)))
            SELECT count(*) FROM blocked
            """, connection);
        command.Parameters.AddWithValue("holder", holderPid);

        return (long)(await command.ExecuteScalarAsync())!;
    }
}
