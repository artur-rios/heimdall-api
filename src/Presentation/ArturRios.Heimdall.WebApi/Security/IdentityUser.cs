using ArturRios.Util.WebApi.Security.Interfaces;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     The caller identity this API carries on an authenticated request, rebuilt from the token's
///     claims by <see cref="IdentityUserMapper" /> (UC-11, FR-AU-04). Every identifier is a
///     <c>PublicId</c>: internal <c>bigint</c> Ids never reach a token or the request pipeline
///     (NFR-15).
/// </summary>
/// <param name="Id">The person's <c>PublicId</c>.</param>
/// <param name="RoleId">The person's role value (see <c>Roles</c>).</param>
/// <param name="ScopeId">
///     The <c>PublicId</c> of the scope a <c>User</c> belongs to; <c>null</c> for a
///     <c>ScopeAdmin</c> or <c>SystemAdmin</c>.
/// </param>
/// <param name="OwnedScopeIds">
///     The <c>PublicId</c>s of the scopes a <c>ScopeAdmin</c> owns; empty for a <c>User</c> or
///     <c>SystemAdmin</c>.
/// </param>
public sealed record IdentityUser(
    Guid Id,
    int RoleId,
    Guid? ScopeId,
    IReadOnlyCollection<Guid> OwnedScopeIds) : IAuthenticatedUser
{
    /// <summary>
    ///     The caller's display name, included on full authentication tokens so downstream services
    ///     can provision a local profile without calling Heimdall on the request path.
    /// </summary>
    public string? DisplayName { get; init; }

    /// <summary>
    ///     The names of the acting scope's permissions whose <c>IncludeAsJwtClaim</c> flag is set,
    ///     folded into the token at login so a downstream caller can authorize on them (UC-31…UC-35).
    ///     Empty for a <c>SystemAdmin</c> (no scope) and when a scope has no flagged permissions.
    /// </summary>
    public IReadOnlyCollection<string> ScopePermissionClaims { get; init; } = [];

    /// <summary>An identity carrying no scope claim, for a <c>SystemAdmin</c>.</summary>
    public IdentityUser(Guid id, int roleId) : this(id, roleId, null, [])
    {
    }

    /// <summary>
    ///     Whether this identity comes from a UC-38 challenge token rather than a full authentication
    ///     token (FR-2F-07, NFR-17) — set on the token by <c>JwtTwoFactorChallengeTokenIssuer</c> and
    ///     read back here by <see cref="IdentityUserMapper" />. <see cref="MfaPendingGuardFilter" />
    ///     rejects every request where this is <c>true</c>, per FR-2F-10.
    /// </summary>
    public bool MfaPending { get; init; }

    /// <summary>
    ///     Whether the person holds a customer account (FR-BI-12): such a <c>ScopeAdmin</c> may act before owning a
    ///     scope. Written to the token as <c>customerAccount: "true"</c> only when true.
    /// </summary>
    public bool HoldsCustomerAccount { get; init; }

    /// <summary>
    ///     Which challenge a UC-38 challenge token stands for — set alongside <see cref="MfaPending" />
    ///     by <c>JwtTwoFactorChallengeTokenIssuer</c>, <c>null</c> on every other token. UC-38 honours
    ///     the token only while this still equals the configuration's outstanding challenge, which is
    ///     what makes a challenge redeemable once (FR-2F-10).
    /// </summary>
    public Guid? ChallengeId { get; init; }

    /// <summary>
    ///     Whether this identity comes from a subject-rights-only token — issued at sign-in to an
    ///     identity whose processing is restricted (NFR-24), by <c>JwtAuthTokenIssuer</c>.
    ///     <see cref="SubjectRightsOnlyGuardFilter" /> refuses such a token on every action not marked
    ///     <see cref="DataSubjectRightAttribute" />.
    /// </summary>
    public bool SubjectRightsOnly { get; init; }

    /// <summary>
    ///     The person's <c>SecurityStamp</c> when the token was issued (FR-AU-11), carried by every
    ///     person token — full, challenge and subject-rights-only — and <c>null</c> on a Google User's,
    ///     which has no credential of its own here to rotate. <see cref="ActorLivenessFilter" />
    ///     refuses a person token whose stamp is missing or no longer the person's.
    /// </summary>
    public Guid? SecurityStamp { get; init; }
}
