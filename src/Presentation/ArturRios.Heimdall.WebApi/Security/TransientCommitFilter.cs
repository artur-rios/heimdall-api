using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     Answers the request whose commit failed for a temporary reason (<see cref="TransientCommitException" />)
///     with <c>503 Service Unavailable</c> and <see cref="RelationalErrors.TransientMessage" />, as a save that
///     fails the same way is answered (#413).
/// </summary>
/// <remarks>
///     <para>
///         <b>Why here.</b> A database that is unreachable, restarting or out of resources fails whatever is
///         sent to it next. A save through a repository returns that as its error, which
///         <see cref="DataAccessMessageMap" /> maps to 503. A commit has no result to return it in, so it
///         threw the provider's exception, and the exception middleware answered 500, as for a fault nobody
///         can act on: the same outage told one caller to retry and another that the API was broken,
///         depending on which statement it met. Every commit the API makes is classified where it is made
///         (<c>ClassifiedCommits</c>, by the library's own rule for a save), and this is the one place every
///         action's exceptions pass.
///     </para>
///     <para>
///         <b>The same answer, not a similar one.</b> The status and the envelope are the ones
///         <see cref="DeadlockVictimFilter" /> gives a deadlock's victim, which are a handler's for the
///         repository's message: a null <c>data</c>, the message as the only error, no <c>Retry-After</c>.
///     </para>
///     <para>
///         <b>What was kept is not known.</b> Unlike a deadlock's victim, whose transaction the database
///         rolled back, a commit that fails this way may have been applied: the database can commit and lose
///         the connection before it says so. Nothing here retries, since the request's writes may already
///         stand. The caller sends the request again and is answered on what is stored by then: as the
///         first time when nothing was kept, and with the operation's answer for a repeat (a spent token,
///         for instance) when it was.
///     </para>
///     <para>
///         <b>Only a commit.</b> Recognised by its type anywhere in the exception's chain, and by nothing
///         else: the same provider exception raised by a read, a lock statement or a write made outside a
///         repository is not a <see cref="TransientCommitException" /> and goes on to the exception
///         middleware as before. A commit that fails for any other reason does too.
///     </para>
///     <para>
///         <b>The log.</b> As for a deadlock's victim, the exception is handed to
///         <see cref="ServerErrorLoggingFilter" />, whose one line for the 503, at Warning, carries it: the
///         type says it was the commit, and the provider's exception inside it says why.
///     </para>
/// </remarks>
public class TransientCommitFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (IsTransientCommit(context.Exception))
        {
            TemporarilyUnavailableAnswer.Give(context);
        }
    }

    private static bool IsTransientCommit(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TransientCommitException)
            {
                return true;
            }
        }

        return false;
    }
}
