using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>
///     Holds a context just after the first command that matches, until the test lets it go: the request has
///     then taken that statement's row locks and not yet asked for its next ones. What a lock-order test needs
///     (#260), where <see cref="PauseBefore" /> holds a request before a write so that it holds nothing of it.
/// </summary>
/// <remarks>
///     Fires once. The wait is bounded, so a test that never resumes fails rather than hangs.
/// </remarks>
public sealed class PauseAfter : DbCommandInterceptor
{
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(30);

    private readonly Func<DbCommand, bool> _matches;
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _fired;

    /// <param name="prefix">What the command starts with, case-insensitively.</param>
    /// <param name="containing">What it must also contain, to tell two statements on one table apart.</param>
    public PauseAfter(string prefix, string? containing = null) : this(command =>
        command.CommandText.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        (containing is null || command.CommandText.Contains(containing, StringComparison.OrdinalIgnoreCase)))
    {
    }

    private PauseAfter(Func<DbCommand, bool> matches) => _matches = matches;

    /// <summary>
    ///     Holds after the first <c>INSERT</c>, <c>UPDATE</c> or <c>DELETE</c> sent inside a transaction: the
    ///     first lock the request's transaction takes, whichever statement that is.
    /// </summary>
    public static PauseAfter FirstWriteInTransaction() => new(command =>
        command.Transaction is not null &&
        s_writes.Any(write => command.CommandText.TrimStart().StartsWith(write, StringComparison.OrdinalIgnoreCase)));

    private static readonly string[] s_writes = ["INSERT", "UPDATE", "DELETE"];

    /// <summary>Completes when the matching command has run and the context is held.</summary>
    public Task Reached => _reached.Task;

    /// <summary>
    ///     The server process of the connection held, once <see cref="Reached" /> has completed: what a test
    ///     watches in <c>pg_stat_activity</c> when the held request is one it sent through HTTP, whose context it
    ///     never sees.
    /// </summary>
    public int Pid { get; private set; }

    public void Resume() => _resume.TrySetResult();

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
        CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        await HoldIfMatchingAsync(command);
        return result;
    }

    public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command,
        CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await HoldIfMatchingAsync(command);
        return result;
    }

    public override async ValueTask<object?> ScalarExecutedAsync(DbCommand command,
        CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        await HoldIfMatchingAsync(command);
        return result;
    }

    private async Task HoldIfMatchingAsync(DbCommand command)
    {
        if (!_matches(command) || Interlocked.Exchange(ref _fired, 1) == 1)
        {
            return;
        }

        Pid = (command.Connection as NpgsqlConnection)?.ProcessID ?? 0;
        _reached.TrySetResult();
        await _resume.Task.WaitAsync(s_bound);
    }
}
