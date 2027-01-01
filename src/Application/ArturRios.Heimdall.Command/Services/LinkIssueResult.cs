namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     How the issuing of a password-reset or verification link ended (<see cref="IPasswordResetService" />,
///     <see cref="IEmailVerificationService" />): the errors of the repository write that could not store its
///     token, or none when the token was stored and the link handed to the sender.
/// </summary>
/// <remarks>
///     On errors nothing was mailed: a link whose token is not stored would be refused when followed (AF-13c,
///     AF-14c), so it is never sent (#394). A caller that answers somebody returns the errors, which
///     <c>DataAccessMessageMap</c> gives their status; one that does not logs them, since nothing else will.
///     What became of the mail itself is not in here: a delivery failure is the sender's to log and is never
///     reported, as for every email this API sends.
/// </remarks>
public sealed record LinkIssueResult(IReadOnlyList<string> Errors)
{
    /// <summary>The token was stored and the link handed to the sender.</summary>
    public static LinkIssueResult Sent { get; } = new([]);

    public bool Failed => Errors.Count > 0;
}
