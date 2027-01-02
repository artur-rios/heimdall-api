using System.Diagnostics;
using ArturRios.Heimdall.Command.Services;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     Writes one log line for every 5xx response an action produces — at Error, with the route
///     template, the status code and the trace id (#227).
/// </summary>
/// <remarks>
///     <para>
///         Handlers return persistence and other server faults to the client as a message and a status
///         code, and nothing else wrote them down: the response said "failed" and the log said nothing,
///         so the cause of a 500 could not be found from the trace id the caller held. A result filter
///         sees every such response whatever produced it, so no handler has to remember to log.
///     </para>
///     <para>
///         An exception that escapes the action never reaches a result filter: <c>ExceptionMiddleware</c>
///         catches it and already logs it at Error with its stack trace, inside the request's activity,
///         so this filter does not log it a second time. The two together leave one line per 5xx.
///     </para>
///     <para>
///         The route is the template (<c>api/person/{publicId}</c>), never the raw path, and the line
///         carries no query string, body, header or caller identity: ids and addresses in a log are
///         personal data the retention schedule would then have to cover (NFR-22). 503 is logged at
///         Warning instead — in this API it is always a deliberate answer (a saturated password-hash
///         gate, which <see cref="PasswordHashSaturationFilter" /> keeps out of the error log, a
///         readiness probe reporting the database down, or a statement the database could not take just
///         then: a repository's transient failure, the request ended to break a deadlock, a commit that
///         failed for a temporary reason, #413, the same failure of any other statement, a read included,
///         #422, or a holder's deletion that found a row of theirs committed after its locks, #402), and a
///         probe every few seconds would otherwise bury real faults.
///     </para>
///     <para>
///         The readiness action carries <see cref="SuppressServerErrorLogAttribute" /> and gets no line
///         here at all: <c>ReadinessCache</c> holds the answer for a window, and the database check
///         writes one Warning per window with the cause, which is the only line an outage should cost.
///     </para>
///     <para>
///         A filter that answers a 5xx for an exception hands it over with
///         <see cref="Explain(HttpContext, Exception)" />, and the line carries it: the filter has handled the
///         exception, so <c>ExceptionMiddleware</c> never sees it, and without it the log would say that a
///         request was answered 503 and not why. <see cref="TemporaryDatabaseFailureFilter" /> does (#382,
///         #413, #422), and so does <see cref="ActorLivenessFilter" /> for its own read. The exception goes
///         beside the line, as the middleware logs the ones it catches, never into its text.
///     </para>
///     <para>
///         A handler that returns a 5xx for something other than what its answer says gives the reason the same
///         way (<see cref="IServerErrorExplainer" />, #426), and the line ends with it. A holder's deletion that
///         found a row of theirs committed after its locks does (#402): it is answered as a statement the
///         database could not take is, nothing is thrown, and its line was that of an outage, word for word. The
///         reason is a fixed text that names the kind of row and never the row (NFR-22).
///     </para>
/// </remarks>
public class ServerErrorLoggingFilter(ILogger<ServerErrorLoggingFilter> logger) : IAlwaysRunResultFilter
{
    private static readonly object s_causeKey = new();
    private static readonly object s_reasonKey = new();

    /// <summary>
    ///     Gives the request's line the exception its 5xx answers: for an exception filter that handles one,
    ///     which nothing else would then log.
    /// </summary>
    public static void Explain(HttpContext context, Exception cause) => context.Items[s_causeKey] = cause;

    /// <summary>
    ///     Gives the request's line the reason for a 5xx its handler returns, where the answer alone would read as
    ///     another failure: for <see cref="HttpContextServerErrorExplainer" />.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="reason">A fixed text, with nothing of the caller or the rows (NFR-22).</param>
    public static void Explain(HttpContext context, string reason) => context.Items[s_reasonKey] = reason;

    public void OnResultExecuting(ResultExecutingContext context)
    {
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
        var statusCode = context.HttpContext.Response.StatusCode;

        if (statusCode < StatusCodes.Status500InternalServerError)
        {
            return;
        }

        if (context.ActionDescriptor.EndpointMetadata.OfType<SuppressServerErrorLogAttribute>().Any())
        {
            return;
        }

        var route = context.ActionDescriptor.AttributeRouteInfo?.Template ?? context.ActionDescriptor.DisplayName;
        var traceId = Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier;
        var level = statusCode == StatusCodes.Status503ServiceUnavailable ? LogLevel.Warning : LogLevel.Error;

        var cause = context.HttpContext.Items.TryGetValue(s_causeKey, out var explained) ? explained as Exception : null;

        if (context.HttpContext.Items.TryGetValue(s_reasonKey, out var given) && given is string reason)
        {
            logger.Log(
                level, cause, "Request to {Route} answered {StatusCode} (trace {TraceId}): {Reason}", route, statusCode,
                traceId, reason);

            return;
        }

        logger.Log(
            level, cause, "Request to {Route} answered {StatusCode} (trace {TraceId})", route, statusCode, traceId);
    }
}
