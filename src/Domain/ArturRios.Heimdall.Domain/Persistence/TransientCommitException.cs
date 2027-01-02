namespace ArturRios.Heimdall.Domain.Persistence;

/// <summary>
///     The commit of a transaction failed for a reason the data store reports as temporary: the connection was
///     lost, the database is restarting or out of resources, the commit timed out (#413).
/// </summary>
/// <remarks>
///     <para>
///         <b>Why a type of its own.</b> The same failure of a save through a repository comes back as the
///         repository's "temporarily unavailable" error, which a request answers <c>503</c>. A commit has no
///         result to carry an error in, so it throws, and the provider's exception alone does not say that it
///         was the commit that failed: a read or a lock statement can raise the same one. A request is
///         answered <c>503</c> for those too (<c>TemporaryDatabaseFailureFilter</c>, #422), but what the
///         failure leaves behind differs, below. This type says which it was, to whatever catches it (a
///         scheduled pass, the two-factor resend) and to whoever reads the log.
///     </para>
///     <para>
///         <b>Whether the transaction was kept is not known.</b> A commit that never reached the database is
///         rolled back; one the database applied before the connection went is kept, and only its answer was
///         lost. Whoever catches this must not assume either. A request is answered as temporarily
///         unavailable, and the same request sent again is decided on what is stored by then: it goes through
///         if nothing was kept, and gets the operation's answer for a repeat if it was.
///     </para>
///     <para>
///         The provider's exception is the <see cref="Exception.InnerException" />. The message is fixed:
///         a provider's text can name a host or a statement, and belongs beside a log line, not in one.
///     </para>
/// </remarks>
public sealed class TransientCommitException(Exception innerException)
    : Exception("A transaction's commit failed for a temporary reason; whether it was applied is not known.", innerException);
