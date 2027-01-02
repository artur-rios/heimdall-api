namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     A write through a repository failed where nobody is answered: in a step of a scheduled pass, or in the
///     audit writer. It carries the errors the repository returned, as the repository returned them (#425).
/// </summary>
/// <remarks>
///     <para>
///         <b>Why a type of its own.</b> A repository returns a failed save as its caller-safe errors (a
///         deadlock's victim or a lost connection as "temporarily unavailable", a conflict as one): the
///         provider's exception is classified there and goes no further, and EF Core logs it. A request's handler
///         returns those errors, so the request gets the status <c>DataAccessMessageMap</c> gives them (#390). A
///         scheduled pass answers nobody and ends a step by throwing, and whoever asks the audit writer for an
///         entry catches what it throws. Both threw an <see cref="InvalidOperationException" /> whose message
///         was the errors joined: what caught it could log the text, and could tell a temporary failure from a
///         conflict only by reading it. Here the errors stay the list the repository returned
///         (<see cref="Errors" />), beside the message that says which write it was.
///     </para>
///     <para>
///         <b>Never thrown to a request.</b> Each place that throws it is caught where it is thrown: a pass's
///         step by the pass, which logs it and takes the step again on its next run, and the audit writer by
///         its caller, which logs it and lets the command's answer stand (NFR-09). The request pipeline does
///         not recognise it (<c>TemporaryDatabaseFailureFilter</c> answers the provider's own exception): a
///         handler that answers somebody returns a write's errors, it does not throw them.
///     </para>
/// </remarks>
/// <param name="message">Which write failed, and its errors, for a log line. Never for an answer.</param>
/// <param name="errors">The errors the repository returned for the write.</param>
public sealed class WriteFailedException(string message, IEnumerable<string> errors) : Exception(message)
{
    /// <summary>
    ///     The repository's errors for the write, unchanged: the data-access library's caller-safe messages
    ///     (<c>RelationalErrors</c>), never a provider's text.
    /// </summary>
    public IReadOnlyList<string> Errors { get; } = [.. errors];
}
