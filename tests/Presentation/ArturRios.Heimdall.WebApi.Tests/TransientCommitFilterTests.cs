using System.Data.Common;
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
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A commit that failed for a temporary reason (<see cref="TransientCommitException" />), bare or wrapped, is
///     answered as a repository write answers its transient failure, and nothing else is answered here: not the
///     same database failure raised by a statement that is not a commit (#413).
/// </summary>
public class TransientCommitFilterTests
{
    public static TheoryData<Exception> FailedCommits =>
    [
        new TransientCommitException(new DatabaseFault(transient: true)),
        new TransientCommitException(new TimeoutException("The database did not answer.")),
        // Whatever wraps it on the way out keeps its cause.
        new InvalidOperationException(
            "The operation failed.", new TransientCommitException(new DatabaseFault(transient: true)))
    ];

    public static TheoryData<Exception> OtherFailures =>
    [
        new InvalidOperationException("Not the database's."),
        // The same failures raised by a read, a lock statement or a write: not a commit's, so not this filter's.
        new DatabaseFault(transient: true),
        new TimeoutException("The database did not answer."),
        new DatabaseFault(transient: false),
        // A repository's transient failure rethrown with its message alone.
        new InvalidOperationException(RelationalErrors.TransientMessage)
    ];

    [UnitTheory]
    [MemberData(nameof(FailedCommits))]
    public void GivenACommitThatFailedForATemporaryReason_WhenItsExceptionReachesTheFilter_ThenItIsAnsweredAsARepositorysTransientFailure(
        Exception exception)
    {
        // Given
        var context = ContextFor(exception);

        // When
        new TransientCommitFilter().OnException(context);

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
    public void GivenACommitThatFailedForATemporaryReason_WhenAnswered_ThenTheLineForIts503CarriesTheException()
    {
        // Given
        var exception = new TransientCommitException(new DatabaseFault(transient: true));
        var context = ContextFor(exception);
        var logger = new RecordingLogger();

        // When the filter has answered and the response's line is written
        new TransientCommitFilter().OnException(context);
        context.HttpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        new ServerErrorLoggingFilter(logger).OnResultExecuted(
            new ResultExecutedContext(context, [], context.Result!, new object()));

        // Then one line, at Warning, with what failed beside it
        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries).Level);
        Assert.Same(exception, Assert.Single(logger.Exceptions));
    }

    [UnitFact]
    public void GivenADeadlocksVictimEndedAtItsCommit_WhenAnsweredByEitherFilter_ThenTheAnswerIsTheSame()
    {
        // Given the victim's abort (40P01) raised by a commit, which the provider reports as transient
        var exception = new TransientCommitException(
            new DatabaseFault(transient: true, sqlState: DeadlockVictimFilter.DeadlockDetected));
        var byCommit = ContextFor(exception);
        var byDeadlock = ContextFor(exception);

        // When
        new TransientCommitFilter().OnException(byCommit);
        new DeadlockVictimFilter().OnException(byDeadlock);

        // Then whichever of the two runs first, the request is answered one way
        var commit = Assert.IsType<ObjectResult>(byCommit.Result);
        var deadlock = Assert.IsType<ObjectResult>(byDeadlock.Result);
        Assert.Equal(deadlock.StatusCode, commit.StatusCode);
        Assert.Equal(
            Assert.IsType<DataOutput<object?>>(deadlock.Value).Errors,
            Assert.IsType<DataOutput<object?>>(commit.Value).Errors);
        Assert.True(byCommit.ExceptionHandled);
        Assert.True(byDeadlock.ExceptionHandled);
    }

    [UnitTheory]
    [MemberData(nameof(OtherFailures))]
    public void GivenAnyOtherFailure_WhenItsExceptionReachesTheFilter_ThenItIsLeftAsItWas(Exception exception)
    {
        // Given
        var context = ContextFor(exception);

        // When
        new TransientCommitFilter().OnException(context);

        // Then it goes on to whatever answered it before
        Assert.Null(context.Result);
        Assert.False(context.ExceptionHandled);
    }

    private static ExceptionContext ContextFor(Exception exception) =>
        new(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), [])
        {
            Exception = exception
        };

    /// <summary>A provider's exception, transient or not, with the SQLSTATE the test gives it.</summary>
    private sealed class DatabaseFault(bool transient, string? sqlState = null)
        : DbException("The database refused the command.")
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
