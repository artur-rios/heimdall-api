using System.Data.Common;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     Answers the request PostgreSQL ended to break a deadlock (<c>40P01</c>) with
///     <c>503 Service Unavailable</c> and <see cref="RelationalErrors.TransientMessage" />, wherever the
///     abort was raised (#382).
/// </summary>
/// <remarks>
///     <para>
///         <b>Why here.</b> Two transactions that each hold a lock the other waits for cannot both go on,
///         so PostgreSQL ends one. The order every write takes its rows in (<c>IInvariantLocks</c>,
///         <c>IScopeCascades</c>, #260) keeps two requests from meeting that way, but not every wait is a
///         row order's to rule out: a code issued and redeemed between two statements of a hard delete, a
///         wait on a unique index, three transactions in a ring. The one ended was answered in two ways.
///         A save through a repository returns the failure as its error, which
///         <see cref="DataAccessMessageMap" /> maps to 503; a set-based statement, a lock statement
///         (<c>SELECT … FOR UPDATE</c>, an advisory lock) or a save made outside a repository throws, and
///         the exception middleware answered 500, as for a fault nobody can act on. It is one event, and
///         the caller's part in it is the same: the transaction was rolled back, and the same request
///         sent again goes through. So the thrown form gets the returned form's answer, in the one place
///         every action's exceptions pass.
///     </para>
///     <para>
///         <b>The same answer, not a similar one.</b> The status is the one
///         <see cref="DataAccessMessageMap" /> gives the message, and the body is the envelope a handler
///         answers it with: a null <c>data</c> and the message as its only error. No <c>Retry-After</c>,
///         as the repository's answer has none: the other transaction has gone on by the time this is
///         written, so there is nothing to wait out.
///     </para>
///     <para>
///         <b>Nothing is half-done.</b> PostgreSQL aborts the victim's transaction as it raises the
///         error, and the exception leaves the handler through the block that disposes it
///         (<c>IWriteTransactions</c>), so a command that writes in one transaction keeps nothing. One
///         that writes statement by statement keeps the statements before the one ended, as it does
///         when the one ended is a repository's and the failure is returned: this filter changes the
///         answer, not what was written.
///     </para>
///     <para>
///         <b>No retry here.</b> Running the action again would run its reads, its guards and its
///         side effects again inside a request whose caller already waited <c>deadlock_timeout</c>;
///         the caller decides whether what it asked still stands.
///     </para>
///     <para>
///         <b>Only <c>40P01</c>.</b> Recognised by SQLSTATE anywhere in the exception's chain, since a
///         save wraps it in a <c>DbUpdateException</c>. A serialization failure (<c>40001</c>) is not
///         included: PostgreSQL raises it at <c>REPEATABLE READ</c> and above, and every transaction
///         here runs at the default, <c>READ COMMITTED</c>. Every other failure goes on as before. So
///         does an exception that carries a repository's error as its text alone: the library has
///         replaced the provider's exception with its message by then, which a timeout gets too. No
///         request raises one: a service that writes through a repository inside a handler's
///         transaction hands the write's errors back to the handler (<c>ScopePurge</c>,
///         <c>ICustomerScopeCascade</c>), which answers them.
///     </para>
///     <para>
///         <b>The log.</b> Handled here, the exception never reaches the exception middleware, which is
///         what logged it. It is handed to <see cref="ServerErrorLoggingFilter" />, whose one line for
///         the 503, at Warning, then carries it: a deadlock is answered and safe to retry, and still
///         worth reading, because each one is an order two writes disagree on.
///     </para>
/// </remarks>
public class DeadlockVictimFilter : IExceptionFilter
{
    /// <summary>PostgreSQL's SQLSTATE for <c>deadlock_detected</c>.</summary>
    public const string DeadlockDetected = "40P01";

    public void OnException(ExceptionContext context)
    {
        if (!IsDeadlockVictim(context.Exception))
        {
            return;
        }

        var output = DataOutput<object?>.New.WithError(RelationalErrors.TransientMessage);

        context.Result = output.ToActionResult(statusMap: DataAccessMessageMap.StatusCodes).Result;
        context.ExceptionHandled = true;

        ServerErrorLoggingFilter.Explain(context.HttpContext, context.Exception);
    }

    private static bool IsDeadlockVictim(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException { SqlState: DeadlockDetected })
            {
                return true;
            }
        }

        return false;
    }
}
