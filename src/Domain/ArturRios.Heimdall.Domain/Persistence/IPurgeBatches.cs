using ArturRios.Data.Relational.Core.Entities;

namespace ArturRios.Heimdall.Domain.Persistence;

/// <summary>
///     The deletes of the scheduled purge (NFR-19): a batch of rows of one table, of which those another
///     transaction holds are passed by and left to the next run (#392).
/// </summary>
/// <remarks>
///     <para>
///         <b>Why the purge never waits.</b> The purge deletes rows that requests write too: a scope's hard
///         delete removes its invitations in one statement, a person's clears them, an application's removes
///         its credentials through their foreign key. Each of those takes the rows it shares with a batch in an
///         order of its own, so a batch that waited for a row could hold one the other needed next, and
///         PostgreSQL would end one of the two (<c>40P01</c>). Giving every such statement one order would have
///         meant changing each write of those tables. A transaction that never waits cannot be one of two that
///         wait for each other, whatever order the other takes its rows in, so the batch locks its rows
///         <c>FOR UPDATE SKIP LOCKED</c> and deletes the ones it got.
///     </para>
///     <para>
///         <b>What it may be used on.</b> A table no foreign key refers to and no trigger fires on a delete
///         from: a delete then touches the batch's own rows and no other, so the row locks the statement skips
///         are the only ones it could have waited for. Deleting a row asks nothing of the rows it refers to.
///         Every table the purge deletes from is such a table, and a test reads the catalog to keep it so.
///     </para>
///     <para>
///         <b>One transaction a batch.</b> The statement is its own transaction, so the locks it takes are gone
///         when it returns, and it is refused inside a transaction the caller opened: rows locked there would
///         stay held while the caller's later statements waited for something else.
///     </para>
/// </remarks>
public interface IPurgeBatches
{
    /// <summary>
    ///     Deletes the rows of <typeparamref name="T" /> with these ids that no other transaction holds, in one
    ///     statement that never waits for a row. A row that is held — being deleted, updated or locked by
    ///     another write — is left as it is, and so is one that is already gone.
    /// </summary>
    /// <returns>How many rows were deleted.</returns>
    /// <exception cref="InvalidOperationException">A transaction is open on the unit of work.</exception>
    Task<int> DeleteUnheldAsync<T, TKey>(IReadOnlyCollection<TKey> ids)
        where T : Entity<TKey>
        where TKey : IEquatable<TKey>;
}
