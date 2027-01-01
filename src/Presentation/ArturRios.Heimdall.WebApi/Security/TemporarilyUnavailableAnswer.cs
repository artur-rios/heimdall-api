using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     The answer an exception filter gives a database failure the caller may retry: the one a handler gives a
///     repository's <see cref="RelationalErrors.TransientMessage" />, so the thrown form of the failure and the
///     returned one cannot drift apart (#382, #413).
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
        var output = DataOutput<object?>.New.WithError(RelationalErrors.TransientMessage);

        context.Result = output.ToActionResult(statusMap: DataAccessMessageMap.StatusCodes).Result;
        context.ExceptionHandled = true;

        ServerErrorLoggingFilter.Explain(context.HttpContext, context.Exception);
    }
}
