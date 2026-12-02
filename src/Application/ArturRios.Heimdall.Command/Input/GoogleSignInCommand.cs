using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to authenticate a Google account against a scope (UC-25, FR-GO-03…FR-GO-11) — signing
///     the account up on its first use and signing it in on every later one. Distinct from
///     <see cref="SetGoogleSignInCommand" />, which is UC-24's toggle for whether a scope allows this
///     at all.
/// </summary>
/// <remarks>
///     Carries no acting person: the endpoint is anonymous, and the only identity involved is the one
///     the Google ID token asserts. No validator either: an absent token fails verification (AF-25a,
///     401) and an empty scope identifier matches no scope (AF-25b, 403), outcomes the use case already
///     names. Its one <c>400</c> (AF-25i) is a code that is not valid, which only the handler can tell,
///     and a malformed code is answered exactly as an unknown one (FR-RI-20).
/// </remarks>
public class GoogleSignInCommand : BaseCommand
{
    /// <summary>Public identifier of the scope the account is signing in to (FR-GO-06).</summary>
    public Guid ScopeId { get; init; }

    /// <summary>The Google ID token the caller obtained from Google, verified before it is trusted.</summary>
    public string IdToken { get; init; } = string.Empty;

    /// <summary>
    ///     Optional: the nonce the client sent Google when it asked for <see cref="IdToken" />. When
    ///     present, the token's <c>nonce</c> claim must equal it exactly (FR-GO-20), which binds the
    ///     token to the client's own sign-in attempt: a client can refuse a token that was not issued
    ///     for its request. Absent or empty, nothing is compared. Whether a token is accepted rests on
    ///     its signature, issuer, audience and expiry.
    /// </summary>
    public string? Nonce { get; init; }

    /// <summary>
    ///     Optional: the registration invitation code mailed to the Google account's address (FR-RI-23). Asked
    ///     of a sign-up alone, by the scope's registration mode: an <c>InviteOnly</c> scope requires one, an
    ///     <c>OpenWithInvites</c> scope takes one, an <c>OpenWithoutInvites</c> scope refuses one. A Google User
    ///     that already exists signs in without it, and one given then is neither checked nor spent. A blank
    ///     code is no code.
    /// </summary>
    public string? InvitationCode { get; init; }
}
