using System.Data.Common;
using ArturRios.Data.Relational.Core.Repositories;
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

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     An exception that carries PostgreSQL's <c>40P01</c>, bare or wrapped, is answered as a repository write
///     answers its transient failure, and nothing else is answered here (#382).
/// </summary>
public class DeadlockVictimFilterTests
{
    public static TheoryData<Exception> Deadlocks =>
    [
        // A set-based statement, a lock statement or a query: the provider's exception as it is.
        new DatabaseFault(DeadlockVictimFilter.DeadlockDetected),
        // A save made outside a repository.
        new DbUpdateException("The save failed.", new DatabaseFault(DeadlockVictimFilter.DeadlockDetected)),
        // An execution strategy's, or any other wrapper that keeps its cause.
        new InvalidOperationException(
            "The operation failed.",
            new DbUpdateException("The save failed.", new DatabaseFault(DeadlockVictimFilter.DeadlockDetected)))
    ];

    public static TheoryData<Exception> OtherFailures =>
    [
        new InvalidOperationException("Not the database's."),
        // A serialization failure: not raised at the isolation level the API runs its transactions at.
        new DatabaseFault("40001"),
        new DatabaseFault("23505"),
        new DatabaseFault("57014"),
        new DatabaseFault(null),
        new DbUpdateException("The save failed.", new DatabaseFault("23503")),
        new TimeoutException("The database did not answer."),
        // A repository's transient failure rethrown with its message alone: it may be a timeout as well.
        new InvalidOperationException(RelationalErrors.TransientMessage)
    ];

    [UnitTheory]
    [MemberData(nameof(Deadlocks))]
    public void GivenADeadlocksVictim_WhenItsExceptionReachesTheFilter_ThenItIsAnsweredAsARepositorysTransientFailure(
        Exception exception)
    {
        // Given
        var context = ContextFor(exception);

        // When
        new DeadlockVictimFilter().OnException(context);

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

    [UnitFact]
    public void GivenADeadlocksVictim_WhenAnswered_ThenTheLineForIts503CarriesTheException()
    {
        // Given
        var exception = new DbUpdateException("The save failed.", new DatabaseFault(DeadlockVictimFilter.DeadlockDetected));
        var context = ContextFor(exception);
        var logger = new RecordingLogger();

        // When the filter has answered and the response's line is written
        new DeadlockVictimFilter().OnException(context);
        context.HttpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        new ServerErrorLoggingFilter(logger).OnResultExecuted(
            new ResultExecutedContext(context, [], context.Result!, new object()));

        // Then one line, at Warning, with what ended the request beside it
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
        new DeadlockVictimFilter().OnException(context);

        // Then it goes on to whatever answered it before
        Assert.Null(context.Result);
        Assert.False(context.ExceptionHandled);
    }

    private static ExceptionContext ContextFor(Exception exception) =>
        new(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), [])
        {
            Exception = exception
        };

    /// <summary>A provider's exception with the SQLSTATE the test gives it.</summary>
    private sealed class DatabaseFault(string? sqlState) : DbException("The database refused the command.")
    {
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
