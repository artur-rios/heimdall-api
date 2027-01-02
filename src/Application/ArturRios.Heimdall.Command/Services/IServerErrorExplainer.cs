namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Says why the current request is answered with a server error its handler returns, for the one line the
///     host logs for that answer (#426).
/// </summary>
/// <remarks>
///     A handler answers with a <c>DataOutput</c>, whose errors are the caller's: a failure that is answered as
///     another is (a holder's deletion that lost a race, as the data store's "temporarily unavailable", #402)
///     reads in the log as that other, and the host cannot tell them apart from the answer. This seam lets the
///     handler say which it was, and the host write it on the line it already writes, as
///     <see cref="IRetryAfterAdvisor" /> does for a header. A failure that is thrown needs none: the exception
///     goes beside the line.
/// </remarks>
public interface IServerErrorExplainer
{
    /// <summary>Gives the line of the current request's server error its reason.</summary>
    /// <param name="reason">
    ///     A fixed text, for the log only: what happened and to which kind of row, never an id, an address or
    ///     anything else of the caller or the rows (NFR-22).
    /// </param>
    void Explain(string reason);
}
