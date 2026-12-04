using System.Text.Json;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Util.WebApi.Security.Constants;
using ArturRios.Util.WebApi.Security.Interfaces;
using Microsoft.IdentityModel.JsonWebTokens;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     Translates between <see cref="IdentityUser" /> and the claims this API's tokens carry
///     (UC-11, FR-AU-04). One class owns both directions, so the claims written when a token is
///     issued and the claims read when it is validated cannot drift apart.
/// </summary>
/// <remarks>
///     Every claim value is a <c>PublicId</c> — an internal <c>bigint</c> Id is never written to a
///     token (NFR-15). Reading is total: any claim that cannot be interpreted yields <c>null</c>
///     rather than an exception, so a malformed token is rejected as unauthenticated instead of
///     failing the request with a 500. A token carrying <c>tokenKind</c> is an application token
///     (UC-56) and yields <c>null</c>: it is never a person. So does a token whose audience and marks
///     disagree (<see cref="PersonTokenAudiences" />): a challenge or subject-rights-only token is
///     read only under its own audience, and a token under either of those audiences only as that kind.
/// </remarks>
/// <param name="audiences">The person token audiences, against which each token's marks are held.</param>
public class IdentityUserMapper(PersonTokenAudiences audiences) : IAuthenticatedUserMapper
{
    /// <summary>The claim carrying the caller's display name for downstream profile provisioning.</summary>
    public const string DisplayNameClaim = "name";

    /// <summary>The claim holding the scope a <c>User</c> belongs to.</summary>
    public const string ScopeIdClaim = "scopeId";

    /// <summary>The claim holding the scopes a <c>ScopeAdmin</c> owns, comma-separated.</summary>
    public const string OwnedScopeIdsClaim = "ownedScopeIds";

    /// <summary>The claim holding the flagged scope-permission names, as a JSON array.</summary>
    public const string ScopePermissionClaimsClaim = "scopePermissions";

    /// <summary>
    ///     The claim marking a token as a UC-38 challenge token rather than a full authentication
    ///     token (FR-2F-07, NFR-17). Present and <c>"true"</c> only on a challenge token; omitted on
    ///     every other token, the same way the scope claims are omitted when they do not apply.
    /// </summary>
    public const string MfaPendingClaim = "mfaPending";

    /// <summary>
    ///     The claim naming which challenge a UC-38 challenge token stands for (FR-2F-10). Present
    ///     only on a challenge token, beside <see cref="MfaPendingClaim" />.
    /// </summary>
    public const string ChallengeIdClaim = "challengeId";

    /// <summary>
    ///     The claim marking a token as subject-rights-only (NFR-24): issued to a restricted identity,
    ///     and admitted only where the subject exercises their own rights. Present and <c>"true"</c>
    ///     only on such a token.
    /// </summary>
    public const string SubjectRightsOnlyClaim = "subjectRightsOnly";

    /// <summary>
    ///     The claim carrying the person's security stamp at issuance (FR-AU-11). Present on every
    ///     person token; omitted on a Google User's, which has no stamp.
    /// </summary>
    public const string SecurityStampClaim = "sst";

    /// <summary>
    ///     The claim marking a customer account's holder (FR-BI-12). Present and <c>"true"</c> only for one.
    /// </summary>
    public const string CustomerAccountClaim = "customerAccount";

    private const char OwnedScopeIdsSeparator = ',';

    public Dictionary<string, string> ToClaims(IAuthenticatedUser user)
    {
        var claims = new Dictionary<string, string>
        {
            [TokenClaimKeys.Id] = user.Id.ToString(),
            [TokenClaimKeys.RoleId] = user.RoleId.ToString()
        };

        if (user is not IdentityUser identityUser)
        {
            return claims;
        }

        if (!string.IsNullOrWhiteSpace(identityUser.DisplayName))
        {
            claims[DisplayNameClaim] = identityUser.DisplayName;
        }

        // FR-AU-04: a User carries their scope, a ScopeAdmin the scopes they own, a SystemAdmin
        // neither. The claims are omitted rather than emitted empty, so a token never suggests a
        // scope association the person does not have.
        if (identityUser.ScopeId is not null)
        {
            claims[ScopeIdClaim] = identityUser.ScopeId.Value.ToString();
        }

        if (identityUser.OwnedScopeIds.Count > 0)
        {
            claims[OwnedScopeIdsClaim] = string.Join(
                OwnedScopeIdsSeparator, identityUser.OwnedScopeIds);
        }

        // FR-SP (UC-31…UC-35): the flagged scope-permission names travel as a JSON array rather than
        // the comma-separated form above, because — unlike PublicIds — a permission name is a freeform
        // string and may contain the separator. Omitted when empty, like the scope claims.
        if (identityUser.ScopePermissionClaims.Count > 0)
        {
            claims[ScopePermissionClaimsClaim] =
                JsonSerializer.Serialize(identityUser.ScopePermissionClaims);
        }

        // FR-2F-07/NFR-17: only a UC-38 challenge token carries this claim, and only when true —
        // omitted rather than emitted "false", like every other optional claim here.
        if (identityUser.MfaPending)
        {
            claims[MfaPendingClaim] = "true";
        }

        if (identityUser.ChallengeId is not null)
        {
            claims[ChallengeIdClaim] = identityUser.ChallengeId.Value.ToString();
        }

        // FR-BI-12: likewise present only when true.
        if (identityUser.HoldsCustomerAccount)
        {
            claims[CustomerAccountClaim] = "true";
        }

        // NFR-24: likewise present only when true.
        if (identityUser.SubjectRightsOnly)
        {
            claims[SubjectRightsOnlyClaim] = "true";
        }

        // FR-AU-11: omitted rather than emitted empty when there is no stamp, like the scope claims.
        if (identityUser.SecurityStamp is not null)
        {
            claims[SecurityStampClaim] = identityUser.SecurityStamp.Value.ToString();
        }

        return claims;
    }

    public IAuthenticatedUser? FromClaims(IReadOnlyDictionary<string, string> claims)
    {
        // TH-35: an application token is never a person, whatever else it carries. PersonTokenValidator
        // also refuses the application audience; this check keeps one off every endpoint but UC-57's,
        // which validates application tokens itself, whatever audience it names.
        if (claims.ContainsKey(ApplicationTokenClaims.TokenKind))
        {
            return null;
        }

        if (!TryReadGuid(claims, TokenClaimKeys.Id, out var id))
        {
            return null;
        }

        if (!claims.TryGetValue(TokenClaimKeys.RoleId, out var rawRole) ||
            !int.TryParse(rawRole, out var roleId) ||
            !Enum.IsDefined(typeof(Roles), roleId))
        {
            return null;
        }

        var scopeId = TryReadGuid(claims, ScopeIdClaim, out var parsedScopeId)
            ? parsedScopeId
            : (Guid?)null;

        var identity = new IdentityUser(id, roleId, scopeId, ReadOwnedScopeIds(claims))
        {
            DisplayName = claims.GetValueOrDefault(DisplayNameClaim),
            ScopePermissionClaims = ReadScopePermissionClaims(claims),
            MfaPending = claims.TryGetValue(MfaPendingClaim, out var rawMfaPending) &&
                         bool.TryParse(rawMfaPending, out var parsedMfaPending) &&
                         parsedMfaPending,
            ChallengeId = TryReadGuid(claims, ChallengeIdClaim, out var challengeId)
                ? challengeId
                : null,
            HoldsCustomerAccount = claims.TryGetValue(CustomerAccountClaim, out var rawCustomerAccount) &&
                                   bool.TryParse(rawCustomerAccount, out var parsedCustomerAccount) &&
                                   parsedCustomerAccount,
            SubjectRightsOnly = claims.TryGetValue(SubjectRightsOnlyClaim, out var rawSubjectRightsOnly) &&
                                bool.TryParse(rawSubjectRightsOnly, out var parsedSubjectRightsOnly) &&
                                parsedSubjectRightsOnly,
            // An unreadable stamp is read as none. That is not a softer outcome: ActorLivenessFilter
            // refuses a person token without one.
            SecurityStamp = TryReadGuid(claims, SecurityStampClaim, out var securityStamp)
                ? securityStamp
                : null
        };

        return AudienceAgrees(claims, identity) ? identity : null;
    }

    /// <summary>
    ///     Whether the token's audience is the one its marks call for (TH-06, TH-35): the challenge
    ///     audience exactly when <see cref="IdentityUser.MfaPending" /> is set, the subject-rights
    ///     audience exactly when <see cref="IdentityUser.SubjectRightsOnly" /> is, and neither on any
    ///     other token.
    /// </summary>
    /// <remarks>
    ///     <see cref="PersonTokenValidator" /> admits only the three person audiences, but not which
    ///     one goes with which marks. Without this a full-audience token carrying a mark would be read
    ///     as marked, and a challenge-audience token without one as a sign-in. No issuer writes either,
    ///     so either is refused rather than read as whichever half is believed. Any other audience is
    ///     held to the full token's rule here; it never gets this far through the bearer path.
    /// </remarks>
    private bool AudienceAgrees(IReadOnlyDictionary<string, string> claims, IdentityUser identity)
    {
        var audience = claims.GetValueOrDefault(JwtRegisteredClaimNames.Aud);

        return identity.MfaPending == string.Equals(audience, audiences.TwoFactorChallenge, StringComparison.Ordinal) &&
               identity.SubjectRightsOnly == string.Equals(audience, audiences.SubjectRights, StringComparison.Ordinal);
    }

    private static IReadOnlyCollection<Guid> ReadOwnedScopeIds(IReadOnlyDictionary<string, string> claims)
    {
        if (!claims.TryGetValue(OwnedScopeIdsClaim, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        // An unparseable entry is dropped rather than failing the whole token: the remaining owned
        // scopes are still a true statement about the caller, and authorization is a per-scope
        // check anyway.
        return
        [
            .. raw
                .Split(OwnedScopeIdsSeparator, StringSplitOptions.RemoveEmptyEntries |
                                               StringSplitOptions.TrimEntries)
                .Select(entry => Guid.TryParse(entry, out var scopeId) ? scopeId : (Guid?)null)
                .Where(scopeId => scopeId is not null)
                .Select(scopeId => scopeId!.Value)
        ];
    }

    private static IReadOnlyCollection<string> ReadScopePermissionClaims(IReadOnlyDictionary<string, string> claims)
    {
        if (!claims.TryGetValue(ScopePermissionClaimsClaim, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        // A malformed permission claim is dropped rather than failing the whole token, mirroring
        // ReadOwnedScopeIds: the remaining identity is still a true statement about the caller, and
        // authorization on permissions is a separate check anyway.
        try
        {
            return JsonSerializer.Deserialize<List<string>>(raw) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool TryReadGuid(
        IReadOnlyDictionary<string, string> claims, string key, out Guid value)
    {
        value = Guid.Empty;

        return claims.TryGetValue(key, out var raw) && Guid.TryParse(raw, out value);
    }
}
