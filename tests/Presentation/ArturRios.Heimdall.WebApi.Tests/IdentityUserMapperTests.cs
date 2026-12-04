using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.WebApi.Security.Constants;
using Microsoft.IdentityModel.JsonWebTokens;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for IdentityUserMapper (UC-11, FR-AU-04). One class owns writing and reading the token
// claims, so the property that matters is the round trip: whatever ToClaims writes, FromClaims must
// give back. Reading is also total — a claim set it cannot interpret yields null, never an
// exception, so a malformed token is rejected as unauthenticated rather than failing with a 500.
// And a token is read only when its audience agrees with its challenge and subject-rights marks.
public class IdentityUserMapperTests
{
    private const string PersonAudience = "heimdall-unit";
    private const string ChallengeAudience = PersonAudience + PersonTokenAudiences.TwoFactorChallengeSuffix;
    private const string SubjectRightsAudience = PersonAudience + PersonTokenAudiences.SubjectRightsSuffix;

    private static readonly IdentityUserMapper s_mapper = new(new PersonTokenAudiences(PersonAudience));

    /// <summary>The claims a token for <paramref name="user" /> carries once issued under <paramref name="audience" />.</summary>
    private static Dictionary<string, string> IssuedUnder(string audience, IdentityUser user)
    {
        var claims = s_mapper.ToClaims(user);
        claims[JwtRegisteredClaimNames.Aud] = audience;

        return claims;
    }

    [UnitFact]
    public void GivenUserIdentity_WhenRoundTrippingClaims_ThenScopeIsPreserved()
    {
        // Given
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.User, Guid.NewGuid(), [])
        {
            DisplayName = "Ada Lovelace"
        };

        // When
        var restored = s_mapper.FromClaims(s_mapper.ToClaims(user));

        // Then
        Assert.Equal(user, restored);
        Assert.Equal("Ada Lovelace", s_mapper.ToClaims(user)[IdentityUserMapper.DisplayNameClaim]);
    }

    [UnitFact]
    public void GivenScopeAdminIdentity_WhenRoundTrippingClaims_ThenOwnedScopesArePreservedInOrder()
    {
        // Given a ScopeAdmin owning several scopes, which travel as one comma-separated claim
        var owned = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.ScopeAdmin, null, owned);

        // When
        var restored = (IdentityUser)s_mapper.FromClaims(s_mapper.ToClaims(user))!;

        // Then
        Assert.Null(restored.ScopeId);
        Assert.Equal(owned, restored.OwnedScopeIds);
    }

    [UnitFact]
    public void GivenSystemAdminIdentity_WhenWritingClaims_ThenNoScopeClaimIsEmitted()
    {
        // Given a SystemAdmin, who belongs to no scope
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.SystemAdmin);

        // When
        var claims = s_mapper.ToClaims(user);

        // Then — the claims are absent, not empty: a token never suggests an association the person
        // does not have
        Assert.False(claims.ContainsKey(IdentityUserMapper.ScopeIdClaim));
        Assert.False(claims.ContainsKey(IdentityUserMapper.OwnedScopeIdsClaim));
        Assert.Equal(user, s_mapper.FromClaims(claims));
    }

    [UnitFact]
    public void GivenIdentity_WhenWritingClaims_ThenNoValueIsAnInternalId()
    {
        // Given — NFR-15: every identifier in a token is a PublicId
        var user = new IdentityUser(
            Guid.NewGuid(), (int)Roles.ScopeAdmin, null, [Guid.NewGuid()]);

        // When
        var claims = s_mapper.ToClaims(user);

        // Then every claim but the role parses as a GUID, so none of them is a bigint id
        foreach (var (key, value) in claims.Where(claim => claim.Key != TokenClaimKeys.RoleId))
        {
            Assert.All(
                value.Split(','),
                entry => Assert.True(Guid.TryParse(entry, out _), $"claim '{key}' is not a GUID"));
        }
    }

    [UnitFact]
    public void GivenSubjectRightsOnlyIdentity_WhenRoundTrippingClaims_ThenTheMarkIsPreserved()
    {
        // Given the token a restricted identity is issued at sign-in (NFR-24): subject and role only
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.SystemAdmin) { SubjectRightsOnly = true };

        // When
        var claims = IssuedUnder(SubjectRightsAudience, user);
        var restored = (IdentityUser)s_mapper.FromClaims(claims)!;

        // Then
        Assert.True(restored.SubjectRightsOnly);
        Assert.Equal("true", claims[IdentityUserMapper.SubjectRightsOnlyClaim]);
    }

    [UnitFact]
    public void GivenFullIdentity_WhenWritingClaims_ThenNoSubjectRightsOnlyClaimIsEmitted()
    {
        // Given
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.User, Guid.NewGuid(), []);

        // When
        var claims = s_mapper.ToClaims(user);

        // Then
        Assert.DoesNotContain(IdentityUserMapper.SubjectRightsOnlyClaim, claims.Keys);
        Assert.False(((IdentityUser)s_mapper.FromClaims(claims)!).SubjectRightsOnly);
    }

    [UnitTheory]
    [InlineData("false")]
    [InlineData("yes")]
    [InlineData("")]
    public void GivenUnreadableSubjectRightsOnlyClaim_WhenReadingClaims_ThenTheTokenIsNotMarked(string value)
    {
        // Given a claim that is not exactly a boolean true
        var claims = s_mapper.ToClaims(new IdentityUser(Guid.NewGuid(), (int)Roles.User));
        claims[IdentityUserMapper.SubjectRightsOnlyClaim] = value;

        // When
        var restored = (IdentityUser)s_mapper.FromClaims(claims)!;

        // Then
        Assert.False(restored.SubjectRightsOnly);
    }

    [UnitFact]
    public void GivenNoClaims_WhenReadingClaims_ThenReturnsNull()
    {
        // Given / When
        var restored = s_mapper.FromClaims(new Dictionary<string, string>());

        // Then
        Assert.Null(restored);
    }

    [UnitTheory]
    [InlineData("not-a-guid", "3")]
    [InlineData("", "3")]
    public void GivenUnparseableIdClaim_WhenReadingClaims_ThenReturnsNull(string id, string role)
    {
        // Given a token whose id claim is not a GUID
        var claims = new Dictionary<string, string>
        {
            [TokenClaimKeys.Id] = id,
            [TokenClaimKeys.RoleId] = role
        };

        // When / Then
        Assert.Null(s_mapper.FromClaims(claims));
    }

    [UnitTheory]
    [InlineData("not-a-number")]
    [InlineData("")]
    [InlineData("99")]
    public void GivenUnusableRoleClaim_WhenReadingClaims_ThenReturnsNull(string role)
    {
        // Given a role claim that is not a number, or is a number that names no role — a token
        // claiming role 99 must not authenticate anyone
        var claims = new Dictionary<string, string>
        {
            [TokenClaimKeys.Id] = Guid.NewGuid().ToString(),
            [TokenClaimKeys.RoleId] = role
        };

        // When / Then
        Assert.Null(s_mapper.FromClaims(claims));
    }

    [UnitFact]
    public void GivenMalformedScopeClaim_WhenReadingClaims_ThenIdentityIsReadWithoutIt()
    {
        // Given a valid identity carrying an unparseable scope claim
        var id = Guid.NewGuid();
        var claims = new Dictionary<string, string>
        {
            [TokenClaimKeys.Id] = id.ToString(),
            [TokenClaimKeys.RoleId] = ((int)Roles.User).ToString(),
            [IdentityUserMapper.ScopeIdClaim] = "not-a-guid"
        };

        // When
        var restored = (IdentityUser)s_mapper.FromClaims(claims)!;

        // Then — the caller is still identified, but claims no scope, so scope-based authorization
        // denies rather than granting on a value nobody could read
        Assert.Equal(id, restored.Id);
        Assert.Null(restored.ScopeId);
    }

    [UnitFact]
    public void GivenPartlyMalformedOwnedScopeClaim_WhenReadingClaims_ThenOnlyReadableScopesSurvive()
    {
        // Given one readable and one unreadable owned scope id
        var readable = Guid.NewGuid();
        var claims = new Dictionary<string, string>
        {
            [TokenClaimKeys.Id] = Guid.NewGuid().ToString(),
            [TokenClaimKeys.RoleId] = ((int)Roles.ScopeAdmin).ToString(),
            [IdentityUserMapper.OwnedScopeIdsClaim] = $"{readable},not-a-guid"
        };

        // When
        var restored = (IdentityUser)s_mapper.FromClaims(claims)!;

        // Then
        Assert.Equal([readable], restored.OwnedScopeIds);
    }

    [UnitFact]
    public void GivenIdentityWithScopePermissionClaims_WhenRoundTrippingClaims_ThenClaimsArePreserved()
    {
        // Given an identity carrying the names of its scope's flagged permissions
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.User, Guid.NewGuid(), [])
        {
            ScopePermissionClaims = ["documents.read", "documents.write"]
        };

        // When
        var restored = (IdentityUser)s_mapper.FromClaims(s_mapper.ToClaims(user))!;

        // Then — the permission names survive the round trip, in order
        Assert.Equal(user.ScopePermissionClaims, restored.ScopePermissionClaims);
    }

    [UnitFact]
    public void GivenIdentityWithNoScopePermissionClaims_WhenWritingClaims_ThenNoPermissionClaimIsEmitted()
    {
        // Given an identity with no flagged permissions
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.SystemAdmin);

        // When
        var claims = s_mapper.ToClaims(user);

        // Then — the claim is absent, not empty, so a token never claims permissions the caller lacks
        Assert.False(claims.ContainsKey(IdentityUserMapper.ScopePermissionClaimsClaim));
    }

    [UnitFact]
    public void GivenMalformedScopePermissionClaim_WhenReadingClaims_ThenIdentityIsReadWithoutIt()
    {
        // Given a valid identity carrying an unparseable permission claim
        var id = Guid.NewGuid();
        var claims = new Dictionary<string, string>
        {
            [TokenClaimKeys.Id] = id.ToString(),
            [TokenClaimKeys.RoleId] = ((int)Roles.User).ToString(),
            [IdentityUserMapper.ScopePermissionClaimsClaim] = "not-json"
        };

        // When
        var restored = (IdentityUser)s_mapper.FromClaims(claims)!;

        // Then — the caller is still identified, but carries no permission claim, mirroring how a
        // malformed scope claim is dropped rather than rejecting the whole token
        Assert.Equal(id, restored.Id);
        Assert.Empty(restored.ScopePermissionClaims);
    }

    [UnitFact]
    public void GivenATokenKindClaim_WhenReadingClaims_ThenNoIdentityIsBuilt()
    {
        // Given — a claim set that would otherwise be a valid SystemAdmin, but marked as an
        // application token (TH-35): Heimdall's middleware checks no audience, so this is what keeps
        // an application token off every person endpoint even if it ever carried a role
        var claims = s_mapper.ToClaims(new IdentityUser(Guid.NewGuid(), (int)Roles.SystemAdmin));
        claims[ApplicationTokenClaims.TokenKind] = ApplicationTokenClaims.ApplicationKind;

        // When
        var user = s_mapper.FromClaims(claims);

        // Then
        Assert.Null(user);
    }

    [UnitTheory]
    [InlineData(PersonAudience, false, false)]
    [InlineData(ChallengeAudience, true, false)]
    [InlineData(SubjectRightsAudience, false, true)]
    public void GivenAnAudienceAndTheMarkItCalls_WhenReadingClaims_ThenTheIdentityIsBuiltWithIt(
        string audience, bool mfaPending, bool subjectRightsOnly)
    {
        // Given — each of the three person tokens as its issuer writes it: a full token under the
        // person audience, a challenge under its own with mfaPending, and a restricted identity's
        // under its own with subjectRightsOnly
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.SystemAdmin)
        {
            MfaPending = mfaPending,
            ChallengeId = mfaPending ? Guid.NewGuid() : null,
            SubjectRightsOnly = subjectRightsOnly
        };

        // When
        var restored = s_mapper.FromClaims(IssuedUnder(audience, user));

        // Then
        Assert.Equal(user, restored);
    }

    [UnitTheory]
    [InlineData(PersonAudience, true, false)]
    [InlineData(PersonAudience, false, true)]
    [InlineData(ChallengeAudience, false, false)]
    [InlineData(ChallengeAudience, false, true)]
    [InlineData(ChallengeAudience, true, true)]
    [InlineData(SubjectRightsAudience, false, false)]
    [InlineData(SubjectRightsAudience, true, false)]
    [InlineData(SubjectRightsAudience, true, true)]
    public void GivenAnAudienceAndMarksThatDisagree_WhenReadingClaims_ThenNoIdentityIsBuilt(
        string audience, bool mfaPending, bool subjectRightsOnly)
    {
        // Given — a token whose audience says one kind and whose claims say another (TH-06, TH-35):
        // a full-audience token marked pending or restricted, or a challenge or subject-rights token
        // missing its own mark or carrying the other's. No issuer writes one, so it is refused rather
        // than read as whichever half is believed
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.SystemAdmin)
        {
            MfaPending = mfaPending,
            ChallengeId = mfaPending ? Guid.NewGuid() : null,
            SubjectRightsOnly = subjectRightsOnly
        };

        // When
        var restored = s_mapper.FromClaims(IssuedUnder(audience, user));

        // Then
        Assert.Null(restored);
    }

    [UnitFact]
    public void GivenAChallengeMarkWithNoAudience_WhenReadingClaims_ThenNoIdentityIsBuilt()
    {
        // Given — a pending mark on a token carrying no audience at all, which is not the
        // challenge's, so it is held to the same rule as the full audience
        var claims = s_mapper.ToClaims(
            new IdentityUser(Guid.NewGuid(), (int)Roles.SystemAdmin) { MfaPending = true, ChallengeId = Guid.NewGuid() });

        // When
        var restored = s_mapper.FromClaims(claims);

        // Then
        Assert.Null(restored);
    }

    // FR-AU-11: the security stamp travels on every person token kind, and is absent when there is none.

    [UnitFact]
    public void GivenAPersonWithAStamp_WhenRoundTrippingEachTokenKind_ThenTheStampIsPreserved()
    {
        // Given the three person token kinds, each under its own audience
        var stamp = Guid.NewGuid();
        var full = new IdentityUser(Guid.NewGuid(), (int)Roles.SystemAdmin) { SecurityStamp = stamp };
        var challenge = full with { MfaPending = true, ChallengeId = Guid.NewGuid() };
        var rightsOnly = full with { SubjectRightsOnly = true };

        // When
        var restoredFull = (IdentityUser)s_mapper.FromClaims(IssuedUnder(PersonAudience, full))!;
        var restoredChallenge = (IdentityUser)s_mapper.FromClaims(IssuedUnder(ChallengeAudience, challenge))!;
        var restoredRightsOnly = (IdentityUser)s_mapper.FromClaims(IssuedUnder(SubjectRightsAudience, rightsOnly))!;

        // Then
        Assert.Equal(stamp.ToString(), s_mapper.ToClaims(full)[IdentityUserMapper.SecurityStampClaim]);
        Assert.Equal(stamp, restoredFull.SecurityStamp);
        Assert.Equal(stamp, restoredChallenge.SecurityStamp);
        Assert.Equal(stamp, restoredRightsOnly.SecurityStamp);
    }

    [UnitFact]
    public void GivenAnIdentityWithNoStamp_WhenWritingClaims_ThenNoStampClaimIsEmitted()
    {
        // Given a Google User's identity, which has no stamp
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.User, Guid.NewGuid(), []);

        // When
        var claims = s_mapper.ToClaims(user);

        // Then
        Assert.False(claims.ContainsKey(IdentityUserMapper.SecurityStampClaim));
        Assert.Null(((IdentityUser)s_mapper.FromClaims(claims)!).SecurityStamp);
    }

    [UnitFact]
    public void GivenAnUnreadableStamp_WhenReadingClaims_ThenTheIdentityHasNoStamp()
    {
        // Given — read as none, which the liveness filter then refuses on a person token
        var claims = s_mapper.ToClaims(new IdentityUser(Guid.NewGuid(), (int)Roles.SystemAdmin));
        claims[IdentityUserMapper.SecurityStampClaim] = "not-a-guid";

        // When
        var restored = (IdentityUser)s_mapper.FromClaims(claims)!;

        // Then
        Assert.Null(restored.SecurityStamp);
    }

    [UnitFact]
    public void GivenAnAccountHolder_WhenTheTokenIsIssued_ThenItCarriesCustomerAccountTrue()
    {
        // Given (FR-BI-12)
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.ScopeAdmin) { HoldsCustomerAccount = true };

        // When
        var claims = s_mapper.ToClaims(user);
        var restored = (IdentityUser)s_mapper.FromClaims(claims)!;

        // Then
        Assert.Equal("true", claims[IdentityUserMapper.CustomerAccountClaim]);
        Assert.True(restored.HoldsCustomerAccount);
    }

    [UnitFact]
    public void GivenAnyoneElse_WhenTheTokenIsIssued_ThenTheClaimIsAbsent()
    {
        // Given
        var user = new IdentityUser(Guid.NewGuid(), (int)Roles.ScopeAdmin, null, [Guid.NewGuid()]);

        // When
        var claims = s_mapper.ToClaims(user);

        // Then
        Assert.False(claims.ContainsKey(IdentityUserMapper.CustomerAccountClaim));
        Assert.False(((IdentityUser)s_mapper.FromClaims(claims)!).HoldsCustomerAccount);
    }
}
