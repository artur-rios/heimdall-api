using ArturRios.Heimdall.WebApi.Controllers;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     Every 5xx an action produces leaves one server-side line with the route template, the status and
///     the trace id, and nothing the caller sent (#227).
/// </summary>
public class ServerErrorLoggingFilterTests
{
    private const string Template = "api/person/{publicId}";

    [UnitFact]
    public void GivenAnActionAnswering500_WhenTheResultIsExecuted_ThenOneErrorLineNamesTheRouteStatusAndTrace()
    {
        // Given
        var logger = new RecordingLogger();

        // When
        Run(logger, StatusCodes.Status500InternalServerError, out var traceId);

        // Then
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains(Template, entry.Message);
        Assert.Contains("500", entry.Message);
        Assert.Contains(traceId, entry.Message);
    }

    [UnitFact]
    public void GivenARequestWithAnIdQueryAndBody_WhenItAnswers500_ThenNoneOfThemIsLogged()
    {
        // Given
        var logger = new RecordingLogger();

        // When
        Run(logger, StatusCodes.Status500InternalServerError, out _);

        // Then the raw path, the query string and the caller's address never reach the line
        var entry = Assert.Single(logger.Entries);
        Assert.DoesNotContain("7f3c", entry.Message);
        Assert.DoesNotContain("someone@example.com", entry.Message);
        Assert.DoesNotContain("203.0.113.9", entry.Message);
    }

    [UnitFact]
    public void GivenAnActionAnswering503_WhenTheResultIsExecuted_ThenItIsLoggedAtWarning()
    {
        // Given
        var logger = new RecordingLogger();

        // When
        Run(logger, StatusCodes.Status503ServiceUnavailable, out _);

        // Then a saturated gate or a readiness probe is the system working, not a fault
        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries).Level);
    }

    [UnitFact]
    public void GivenAnExceptionFilterGaveTheCauseOfIts503_WhenTheResultIsExecuted_ThenTheOneLineCarriesIt()
    {
        // Given the exception an exception filter answered 503 for (#382)
        var logger = new RecordingLogger();
        var cause = new InvalidOperationException("The cause.");

        // When
        Run(logger, StatusCodes.Status503ServiceUnavailable, out var traceId, cause: cause);

        // Then the line is the same one, with the exception beside it and not in its text
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal($"Request to {Template} answered 503 (trace {traceId})", entry.Message);
        Assert.Same(cause, Assert.Single(logger.Exceptions));
    }

    [UnitFact]
    public void GivenAHandlerGaveTheReasonForIts503_WhenTheResultIsExecuted_ThenTheOneLineEndsWithIt()
    {
        // Given a handler that answers 503 for something other than a database that went away, and says so (#426)
        var logger = new RecordingLogger();

        // When
        Run(logger, StatusCodes.Status503ServiceUnavailable, out var traceId, reason: "the reason");

        // Then the line is the same one, still at Warning, ending with the reason, and with no exception beside it
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal($"Request to {Template} answered 503 (trace {traceId}): the reason", entry.Message);
        Assert.Empty(logger.Exceptions);
    }

    [UnitFact]
    public void GivenAReasonGivenThroughTheRequestsExplainer_WhenItAnswers503_ThenTheLineCarriesIt()
    {
        // Given the explainer a handler is handed, inside a request
        var logger = new RecordingLogger();
        var httpContext = new DefaultHttpContext { TraceIdentifier = "trace-for-the-test" };
        var explainer = new HttpContextServerErrorExplainer(new HttpContextAccessor { HttpContext = httpContext });

        // When
        explainer.Explain("the reason");
        Run(logger, StatusCodes.Status503ServiceUnavailable, out var traceId, httpContext: httpContext);

        // Then
        Assert.Equal(
            $"Request to {Template} answered 503 (trace {traceId}): the reason", Assert.Single(logger.Entries).Message);
    }

    [UnitFact]
    public void GivenNoRequest_WhenAReasonIsGivenThroughTheExplainer_ThenNothingHappens()
    {
        // Given a scheduled pass, which runs outside any request
        var explainer = new HttpContextServerErrorExplainer(new HttpContextAccessor());

        // When, Then
        Assert.Null(Record.Exception(() => explainer.Explain("the reason")));
    }

    [UnitFact]
    public void GivenAReasonForARequestThatAnswersBelow500_WhenTheResultIsExecuted_ThenNothingIsLogged()
    {
        // Given
        var logger = new RecordingLogger();

        // When
        Run(logger, StatusCodes.Status409Conflict, out _, reason: "the reason");

        // Then a reason is for the line of a server error, and adds none of its own
        Assert.Empty(logger.Entries);
    }

    [UnitFact]
    public void GivenAnActionAnswering500ItReturned_WhenTheResultIsExecuted_ThenTheLineCarriesNoException()
    {
        // Given
        var logger = new RecordingLogger();

        // When
        Run(logger, StatusCodes.Status500InternalServerError, out _);

        // Then
        Assert.Single(logger.Entries);
        Assert.Empty(logger.Exceptions);
    }

    [UnitFact]
    public void GivenTwoReadinessProbesAnswering503_WhenTheirResultsAreExecuted_ThenNoRequestLineIsLogged()
    {
        // Given the real readiness action's own metadata, as routing would hand it to the filter
        var logger = new RecordingLogger();
        var metadata = typeof(HealthCheckController).GetMethod(nameof(HealthCheckController.Ready))!
            .GetCustomAttributes(inherit: true);

        // When two probes within one cache window are answered 503
        Run(logger, StatusCodes.Status503ServiceUnavailable, out _, metadata);
        Run(logger, StatusCodes.Status503ServiceUnavailable, out _, metadata);

        // Then the cache's own once-per-window Warning is the only line, so the filter adds none
        Assert.Empty(logger.Entries);
    }

    [UnitTheory]
    [InlineData(StatusCodes.Status200OK)]
    [InlineData(StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status401Unauthorized)]
    [InlineData(StatusCodes.Status404NotFound)]
    public void GivenAnActionAnsweringBelow500_WhenTheResultIsExecuted_ThenNothingIsLogged(int statusCode)
    {
        // Given
        var logger = new RecordingLogger();

        // When
        Run(logger, statusCode, out _);

        // Then
        Assert.Empty(logger.Entries);
    }

    private static void Run(RecordingLogger logger, int statusCode, out string traceId,
        IEnumerable<object>? endpointMetadata = null, Exception? cause = null, string? reason = null,
        HttpContext? httpContext = null)
    {
        httpContext ??= new DefaultHttpContext();
        httpContext.Response.StatusCode = statusCode;
        httpContext.Request.Path = "/api/person/7f3c0000-0000-0000-0000-000000000000";
        httpContext.Request.QueryString = new QueryString("?email=someone@example.com");
        httpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.9");
        httpContext.TraceIdentifier = "trace-for-the-test";
        traceId = httpContext.TraceIdentifier;

        if (cause is not null)
        {
            ServerErrorLoggingFilter.Explain(httpContext, cause);
        }

        if (reason is not null)
        {
            ServerErrorLoggingFilter.Explain(httpContext, reason);
        }

        var descriptor = new ActionDescriptor
        {
            AttributeRouteInfo = new AttributeRouteInfo { Template = Template },
            EndpointMetadata = [.. endpointMetadata ?? []]
        };
        var actionContext = new ActionContext(httpContext, new RouteData(), descriptor);
        var context = new ResultExecutedContext(actionContext, [], new StatusCodeResult(statusCode), new object());

        new ServerErrorLoggingFilter(logger).OnResultExecuted(context);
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
