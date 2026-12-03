using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     Result of <see cref="Input.GoogleSignInCommand" /> (UC-25): the issued authentication token
///     and when it expires. The same shape as <see cref="LoginCommandOutput" />, because a Google
///     User ends up holding the same kind of token a password login yields — the claims carry the
///     Google User's and the scope's <c>PublicId</c>s (NFR-15), so nothing about the account is
///     repeated here.
/// </summary>
/// <remarks>
///     Says nothing about whether this call signed the account up or signed it in. UC-25 specifies
///     one response for both, and a caller has no use for the distinction: either way they are
///     authenticated, and the Google User row exists.
/// </remarks>
public class GoogleSignInCommandOutput : CommandOutput, IAuditTarget
{
    /// <summary>The signed authentication token, to be sent as a bearer token.</summary>
    public string Token { get; init; } = string.Empty;

    /// <summary>When the token expires, in UTC.</summary>
    public DateTime ExpiresAt { get; init; }

    /// <summary>
    ///     Whether the account's email address is verified (FR-EV-05): the Google User's stored
    ///     flag, refreshed from the ID token verified in this same request whenever that token
    ///     carried an <c>email_verified</c> claim (FR-GO-19). The token is the fresher of the two
    ///     when it speaks; when it is silent the stored value stands, so the field always has an
    ///     answer.
    /// </summary>
    public bool EmailVerified { get; init; }

    /// <summary>
    ///     True when processing of the identity is restricted (NFR-24), so <see cref="Token" /> is a
    ///     subject-rights-only token: it is accepted only where the subject exports, erases, restricts,
    ///     or lifts their own restriction (UC-41, UC-42, UC-44, UC-45), and refused everywhere else.
    ///     A client should offer those actions — lifting the restriction above all — and ask the
    ///     subject to sign in again once it is lifted, for a full token.
    /// </summary>
    public bool ProcessingRestricted { get; init; }

    /// <summary>
    ///     The Google User this call created, or <c>null</c> when it signed an existing one in. Internal, so
    ///     it never reaches the response or the OpenAPI document: the response says nothing about whether
    ///     the call was a sign-up, and the token already names the account.
    /// </summary>
    internal Guid? CreatedGoogleUserId { get; init; }

    /// <summary>
    ///     The Google User a sign-up created, so the anonymous request's audit entry names it (NFR-09). A
    ///     sign-in of an existing Google User names none, as before.
    /// </summary>
    public Guid? AuditTargetId() => CreatedGoogleUserId;
}
