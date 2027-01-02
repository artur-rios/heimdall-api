using System.Data.Common;
using System.Net.Sockets;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     One filter answers every temporary database failure that is thrown, as a repository write answers the one
///     it returns: a deadlock's victim (#382), a commit that failed for a temporary reason (#413), and the failure
///     of any other statement that the data-access library calls transient for a save (#422). Nothing else is
///     answered here: not a timeout or a lost connection that is not the database's, not a cancelled statement,
///     not a failure the library classifies as something else.
/// </summary>
public class TemporaryDatabaseFailureFilterTests
{
    private const string Deadlock = TemporaryDatabaseFailureFilter.DeadlockDetected;

    public static TheoryData<Exception> TemporaryFailures =>
    [
        // A deadlock's victim (40P01). A set-based statement, a lock statement or a query: the provider's
        // exception as it is, whether or not it calls itself transient.
        new DatabaseFault(sqlState: Deadlock),
        // A save made outside a repository.
        new DbUpdateException("The save failed.", new DatabaseFault(sqlState: Deadlock)),
        // An execution strategy's, or any other wrapper that keeps its cause.
        new InvalidOperationException(
            "The operation failed.", new DbUpdateException("The save failed.", new DatabaseFault(sqlState: Deadlock))),

        // A commit that failed for a temporary reason, classified where it was made.
        new TransientCommitException(new DatabaseFault(transient: true)),
        new TransientCommitException(new TimeoutException("The database did not answer.")),
        new InvalidOperationException(
            "The operation failed.", new TransientCommitException(new DatabaseFault(transient: true))),

        // Any other statement: a read, a lock statement, a statement that writes several rows.
        new DatabaseFault(transient: true),
        new DbUpdateException("The save failed.", new DatabaseFault(transient: true)),
        new InvalidOperationException("The operation failed.", new DatabaseFault(transient: true)),
        // A timeout under a provider's exception is the database's, whatever the provider says of itself.
        new DatabaseFault(inner: new TimeoutException("The database did not answer.")),

        // The provider's own, as Npgsql raises them: a connection lost, a command that timed out (a wait for a
        // lock included), a connection that could not be opened.
        new NpgsqlException("Exception while reading from stream", new IOException("The connection was reset.")),
        new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt")),
        new NpgsqlException("Failed to connect to 127.0.0.1:5432", new SocketException((int)SocketError.ConnectionRefused)),
        // The database shutting down (57P01), starting up (57P03), out of connections (53300) or of memory
        // (53200), a connection it dropped (08006).
        Postgres("57P01"),
        Postgres("57P03"),
        Postgres("53300"),
        Postgres("53200"),
        Postgres("08006"),
        // A lock not given within lock_timeout, or to a NOWAIT (55P03), and a serialization failure (40001):
        // neither is raised by the API's own statements, and the provider calls both transient.
        Postgres("55P03"),
        Postgres("40001")
    ];

    public static TheoryData<Exception> OtherFailures =>
    [
        new InvalidOperationException("Not the database's."),
        // A provider's exception that does not call itself transient, whatever its SQLSTATE.
        new DatabaseFault(),
        new DatabaseFault(sqlState: "40001"),
        new DatabaseFault(sqlState: "57014"),
        // A statement the database cancelled, on a statement_timeout or a cancel request (57014).
        Postgres("57014"),
        // What the library classifies first: a unique or integrity violation, and a concurrency conflict.
        new DatabaseFault(sqlState: "23505"),
        new DatabaseFault(transient: true, sqlState: "23505"),
        new DbUpdateException("The save failed.", new DatabaseFault(transient: true, sqlState: "23503")),
        new DbUpdateConcurrencyException("The row changed.", new DatabaseFault(transient: true)),
        // A timeout, a lost connection or a refused one that is not the database's: the email service's, a
        // billing provider's.
        new TimeoutException("The email service did not answer."),
        new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 5 seconds elapsing.",
            new TimeoutException("The operation was canceled.")),
        new IOException("The connection was reset."),
        new HttpRequestException("Connection refused", new SocketException((int)SocketError.ConnectionRefused)),
        // A cancelled statement, the request's own or a deadline's, as Npgsql raises it: with the database's
        // 57014, with the timeout of a cancellation the database did not answer, or with anything else.
        new OperationCanceledException("Query was cancelled", Postgres("57014")),
        new OperationCanceledException("Query was cancelled", new TimeoutException("Timeout during reading attempt")),
        new OperationCanceledException("Query was cancelled", new DatabaseFault(transient: true)),
        // A repository's transient failure rethrown with its message alone.
        new InvalidOperationException(RelationalErrors.TransientMessage)
    ];

    [UnitTheory]
    [MemberData(nameof(TemporaryFailures))]
    public void GivenATemporaryDatabaseFailure_WhenItsExceptionReachesTheFilter_ThenItIsAnsweredAsARepositorysTransientFailure(
        Exception exception)
    {
        // Given
        var context = ContextFor(exception);

        // When
        new TemporaryDatabaseFailureFilter().OnException(context);

        // Then 503, and the envelope a handler answers the same failure with: a null data and the one error
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        Assert.Equal(DataAccessMessageMap.StatusCodes[RelationalErrors.TransientMessage], result.StatusCode);
        var output = Assert.IsType<DataOutput<object?>>(result.Value);
        Assert.Null(output.Data);
        Assert.Equal([RelationalErrors.TransientMessage], output.Errors);
        Assert.Empty(output.Messages);
        Assert.True(context.ExceptionHandled);
        Assert.False(context.HttpContext.Response.Headers.ContainsKey("Retry-After"));
    }

    [UnitTheory]
    [MemberData(nameof(TemporaryFailures))]
    public void GivenATemporaryDatabaseFailure_WhenAnswered_ThenTheLineForIts503CarriesTheException(Exception exception)
    {
        // Given
        var context = ContextFor(exception);
        var logger = new RecordingLogger();

        // When the filter has answered and the response's line is written
        new TemporaryDatabaseFailureFilter().OnException(context);
        context.HttpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        new ServerErrorLoggingFilter(logger).OnResultExecuted(
            new ResultExecutedContext(context, [], context.Result!, new object()));

        // Then one line, at Warning, with what failed beside it
        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries).Level);
        Assert.Same(exception, Assert.Single(logger.Exceptions));
    }

    [UnitTheory]
    [MemberData(nameof(OtherFailures))]
    public void GivenAnyOtherFailure_WhenItsExceptionReachesTheFilter_ThenItIsLeftAsItWas(Exception exception)
    {
        // Given
        var context = ContextFor(exception);

        // When
        new TemporaryDatabaseFailureFilter().OnException(context);

        // Then it goes on to whatever answered it before
        Assert.Null(context.Result);
        Assert.False(context.ExceptionHandled);
    }

    [UnitTheory]
    [MemberData(nameof(TemporaryFailures))]
    [MemberData(nameof(OtherFailures))]
    public void GivenAProvidersExceptionThatIsNoDeadlocksVictim_WhenClassified_ThenItIsTemporaryExactlyWhenTheLibraryCallsItTransientForASave(
        Exception exception)
    {
        // Given a failure that starts at the provider's exception, as a statement's does, and is not a 40P01,
        // which is answered whatever the provider says of it
        if (exception is not DbException { SqlState: not Deadlock })
        {
            return;
        }

        // When / Then the rule is the library's, not a list kept here
        Assert.Equal(
            RelationalErrors.Describe(exception) == RelationalErrors.TransientMessage,
            TemporaryDatabaseFailureFilter.IsTemporary(exception));
    }

    private static ExceptionContext ContextFor(Exception exception) =>
        new(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), [])
        {
            Exception = exception
        };

    /// <summary>The provider's own exception for an error the database reports with <paramref name="sqlState" />.</summary>
    private static PostgresException Postgres(string sqlState) =>
        new("The database refused the command.", "ERROR", "ERROR", sqlState);

    /// <summary>A provider's exception, transient or not, with the SQLSTATE and the cause the test gives it.</summary>
    private sealed class DatabaseFault(bool transient = false, string? sqlState = null, Exception? inner = null)
        : DbException("The database refused the command.", inner)
    {
        public override bool IsTransient => transient;

        public override string? SqlState => sqlState;
    }

    private sealed class RecordingLogger : ILogger<ServerErrorLoggingFilter>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public List<Exception> Exceptions { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));

            if (exception is not null)
            {
                Exceptions.Add(exception);
            }
        }
    }
}
