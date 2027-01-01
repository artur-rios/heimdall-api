using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore.Storage;

namespace ArturRios.Heimdall.Data.Persistence;

/// <summary>
///     The one way this project commits a transaction: a commit that fails for a temporary reason is thrown
///     as a <see cref="TransientCommitException" />, and any other failure as it is (#413).
/// </summary>
/// <remarks>
///     <para>
///         <b>The library's rule, not a list of its own.</b> A failure is temporary when
///         <see cref="RelationalErrors.Describe" /> answers <see cref="RelationalErrors.TransientMessage" />
///         for it: what a repository returns for a save that fails the same way, and what a request is then
///         answered <c>503</c> for. So a commit and a save agree on what is temporary by construction: a
///         provider exception that reports itself transient (a lost connection, a database shutting down or
///         out of resources, the victim of a deadlock) or a timeout, anywhere in the exception's chain.
///     </para>
///     <para>
///         <b>Every commit, so every request.</b> A handler's transaction (<see cref="WriteTransactions" />)
///         and the transactions the persistence services open for themselves all end here, so a commit is
///         classified wherever it is made. Nothing is retried: the transaction may have been applied, and
///         only the caller knows whether what it asked still stands.
///     </para>
///     <para>
///         The scheduled passes commit through the same call. They answer nobody: the exception they log for
///         a failed step is then this one, with the provider's inside it, and the step is taken again on the
///         next run, as before.
///     </para>
/// </remarks>
public static class ClassifiedCommits
{
    /// <summary>
    ///     Commits the transaction. Throws <see cref="TransientCommitException" /> when the commit fails for a
    ///     temporary reason, with the failure as its inner exception, and rethrows any other failure unchanged.
    /// </summary>
    public static async Task CommitClassifiedAsync(
        this IDbContextTransaction transaction, CancellationToken cancellationToken = default)
    {
        try
        {
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception) when (IsTransient(exception))
        {
            throw new TransientCommitException(exception);
        }
    }

    private static bool IsTransient(Exception exception) =>
        RelationalErrors.Describe(exception) == RelationalErrors.TransientMessage;
}
