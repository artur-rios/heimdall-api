using System.Data.Common;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     Answers the request that met a temporary database failure as an exception with
///     <c>503 Service Unavailable</c> and <see cref="RelationalErrors.TransientMessage" />, whichever statement
///     met it: the answer a save through a repository already gives the same failure (NFR-33; #382, #413, #422).
/// </summary>
/// <remarks>
///     <para>
///         <b>Why here.</b> A database that is unreachable, restarting or out of resources fails whatever is
///         sent to it next, and one that breaks a deadlock ends whichever statement was waiting. A save through a
///         repository returns that as its error, which <see cref="DataAccessMessageMap" /> maps to 503. Everything
///         else throws: a read, a lock statement (<c>SELECT … FOR UPDATE</c>, an advisory lock), a statement that
///         writes several rows, a save made outside a repository, a commit. The exception middleware answered
///         those 500, as for a fault nobody can act on, so the same outage told one caller to retry and another
///         that the API was broken, depending on which statement it met. It is one event, and the caller's part
///         in it is the same: the request may be sent again. So the thrown form gets the returned form's answer,
///         in the one place every action's exceptions pass.
///     </para>
///     <para>
///         <b>One rule for every statement.</b> <see cref="IsTemporary" /> is the only place that says which
///         thrown failures are answered this way, so a deadlock's victim, a failed commit and any other statement
///         cannot come to be answered differently. <see cref="ActorLivenessFilter" />, whose read runs before the
///         action and outside any exception filter's reach, asks it too.
///     </para>
///     <para>
///         <b>The same answer, not a similar one.</b> The status is the one
///         <see cref="DataAccessMessageMap" /> gives the message, and the body is the envelope a handler
///         answers it with: a null <c>data</c> and the message as its only error. No <c>Retry-After</c>,
///         as the repository's answer has none: nothing here knows how long the condition lasts.
///     </para>
///     <para>
///         <b>What was kept.</b> This filter changes the answer, not what was written. A statement that fails
///         inside a transaction leaves the handler through the block that disposes it
///         (<c>IWriteTransactions</c>), so a command that writes in one transaction keeps nothing. One that
///         writes statement by statement keeps the statements before the one that failed, as it does when that
///         one is a repository's and the failure is returned. A commit that fails does not say whether the
///         database applied it (<see cref="TransientCommitException" />).
///     </para>
///     <para>
///         <b>No retry here.</b> Running the action again would run its reads, its guards and its side
///         effects again, and after a failed commit its writes may already stand; the caller decides whether
///         what it asked still stands.
///     </para>
///     <para>
///         <b>The log.</b> Handled here, the exception never reaches the exception middleware, which is
///         what logged it. It is handed to <see cref="ServerErrorLoggingFilter" />, whose one line for
///         the 503, at Warning, then carries it: an outage is answered and safe to retry, and still worth
///         reading, and each deadlock is an order two writes disagree on.
///     </para>
/// </remarks>
public class TemporaryDatabaseFailureFilter : IExceptionFilter
{
    /// <summary>PostgreSQL's SQLSTATE for <c>deadlock_detected</c>.</summary>
    public const string DeadlockDetected = "40P01";

    public void OnException(ExceptionContext context)
    {
        if (IsTemporary(context.Exception))
        {
            TemporarilyUnavailableAnswer.Give(context);
        }
    }

    /// <summary>
    ///     Whether <paramref name="exception" /> is a database failure the caller may retry. Three cases, and
    ///     nothing else.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>A deadlock's victim</b>: PostgreSQL's <c>40P01</c> anywhere in the chain, since a save wraps
    ///         it in a <c>DbUpdateException</c> (#382).
    ///     </para>
    ///     <para>
    ///         <b>A commit that failed for a temporary reason</b>: a <see cref="TransientCommitException" />
    ///         anywhere in the chain, classified where the commit was made (<c>ClassifiedCommits</c>, #413).
    ///     </para>
    ///     <para>
    ///         <b>Any other statement's failure that the data-access library calls transient for a save</b>
    ///         (<see cref="RelationalErrors.Describe" />, #422): a provider exception that reports itself
    ///         transient, which Npgsql does for a connection it could not open or lost, a connection pool with
    ///         none left, a command that timed out (a wait for a lock included), and the SQLSTATEs of a database
    ///         shutting down, starting up or out of resources, and a timeout under a provider exception. Not a
    ///         unique or integrity violation, which the library classifies first, nor a conflict of optimistic
    ///         concurrency.
    ///     </para>
    ///     <para>
    ///         <b>The database's failure, not any timeout.</b> The library calls every
    ///         <see cref="TimeoutException" /> transient, since a repository only ever catches the database's.
    ///         The pipeline sees everyone's: the email service's, a billing provider's. So the library's verdict
    ///         counts only when a provider exception (<see cref="DbException" />) is met in the chain before any
    ///         timeout or cancellation. A bare <see cref="TimeoutException" />, an <c>IOException</c> or an HTTP
    ///         client's failure is not the database's and stays the unhandled error it was. So does a cancelled
    ///         statement, the request's own or a deadline's: an <see cref="OperationCanceledException" />,
    ///         whatever it wraps, and PostgreSQL's <c>57014</c>, which the provider does not report as transient.
    ///     </para>
    ///     <para>
    ///         An exception that carries a repository's error as its text alone is not recognised either: the
    ///         library has replaced the provider's exception with its message by then. No request raises one: a
    ///         service that writes through a repository inside a handler's transaction hands the write's errors
    ///         back to the handler (<c>ScopePurge</c>, <c>ICustomerScopeCascade</c>), which answers them. The
    ///         scheduled passes and the audit writer throw such errors as a <c>WriteFailedException</c>, which
    ///         keeps them as errors and is caught where it is thrown (#425); it never reaches this filter, and
    ///         is not recognised here.
    ///     </para>
    /// </remarks>
    public static bool IsTemporary(Exception exception) =>
        IsDeadlockVictimOrFailedCommit(exception)
        || (IsTheDatabases(exception) && RelationalErrors.Describe(exception) == RelationalErrors.TransientMessage);

    private static bool IsDeadlockVictimOrFailedCommit(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TransientCommitException or DbException { SqlState: DeadlockDetected })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether the first thing in the chain that could make the library call the failure transient is a
    ///     provider's exception, and not a timeout or a cancellation from anywhere else.
    /// </summary>
    private static bool IsTheDatabases(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case DbException:
                    return true;
                case TimeoutException or OperationCanceledException:
                    return false;
            }
        }

        return false;
    }
}
