using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     The answer a filter gives a database failure the caller may retry: the one a handler gives a repository's
///     <see cref="RelationalErrors.TransientMessage" />, so the thrown form of the failure and the returned one
///     cannot drift apart (#382, #413, #422).
/// </summary>
internal static class TemporarilyUnavailableAnswer
{
    /// <summary>
    ///     Answers the context's exception with the status <see cref="DataAccessMessageMap" /> gives the message
    ///     and a handler's envelope for it, a null <c>data</c> and the message as its only error, marks the
    ///     exception handled, and hands it to <see cref="ServerErrorLoggingFilter" /> for the response's line.
    /// </summary>
    public static void Give(ExceptionContext context)
    {
        context.Result = Result();
        context.ExceptionHandled = true;

        ServerErrorLoggingFilter.Explain(context.HttpContext, context.Exception);
    }

    /// <summary>
    ///     The same answer from an authorization filter, which runs before the action and outside any exception
    ///     filter's reach: for <paramref name="exception" />, which the filter caught from a read of its own.
    /// </summary>
    public static void Give(AuthorizationFilterContext context, Exception exception)
    {
        context.Result = Result();

        ServerErrorLoggingFilter.Explain(context.HttpContext, exception);
    }

    private static IActionResult? Result() =>
        DataOutput<object?>.New
            .WithError(RelationalErrors.TransientMessage)
            .ToActionResult(statusMap: DataAccessMessageMap.StatusCodes)
            .Result;
}
