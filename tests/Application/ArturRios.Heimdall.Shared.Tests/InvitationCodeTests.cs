using System.Text.RegularExpressions;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Shared.Tests;

// Unit tests for InvitationCode (FR-RI-09): 80 random bits as sixteen Crockford base32 characters,
// shown XXXX-XXXX-XXXX-XXXX and stored as the lowercase hex SHA-256 of the canonical form.
public class InvitationCodeTests
{
    [UnitFact]
    public void GivenANewCode_WhenDisplayed_ThenItIsFourGroupsOfFourCrockfordCharacters()
    {
        // Given / When
        var issued = InvitationCode.New();

        // Then
        Assert.Matches(new Regex("^[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}$"), issued.Display);
        Assert.Equal(64, issued.Hash.Length);
        Assert.Matches(new Regex("^[0-9a-f]{64}$"), issued.Hash);
    }

    // A fixed code holding both 0 and 1, so the aliases are exercised on every run: a random one has
    // neither about a third of the time.
    private const string CanonicalWithZeroAndOne = "0A1B2C3D4E5F6G7H";

    [UnitTheory]
    [InlineData(" oa lb - 2c3d - 4e5f - 6g7h ")]
    [InlineData("OAIB-2C3D-4E5F-6G7H")]
    [InlineData("oaib2c3d4e5f6g7h")]
    [InlineData("0A1B-2C3D-4E5F-6G7H")]
    public void GivenAFixedCodeTypedWithAliasesCaseAndSpacing_WhenDigested_ThenItMatchesTheCanonicalDigest(string typed)
    {
        // Given — O for 0, L or I for 1, any case, hyphens and spaces
        var stored = InvitationCode.Sha256Hex(CanonicalWithZeroAndOne);

        // When
        var hash = InvitationCode.HashOf(typed);

        // Then
        Assert.Equal(stored, hash);
    }

    [UnitFact]
    public void GivenANewCode_WhenDigestedWithoutHyphens_ThenItMatchesTheIssuedDigest()
    {
        // Given
        var issued = InvitationCode.New();

        // When
        var hash = InvitationCode.HashOf(issued.Display.Replace("-", "").ToLowerInvariant());

        // Then
        Assert.Equal(issued.Hash, hash);
    }

    [UnitTheory]
    [InlineData("ABCD-EFGH-JKMN-PQR")]
    [InlineData("ABCD-EFGH-JKMN-PQRST")]
    [InlineData("")]
    [InlineData(null)]
    public void GivenFifteenOrSeventeenCharacters_WhenDigested_ThenNull(string? presented)
    {
        // Given / When
        var hash = InvitationCode.HashOf(presented);

        // Then
        Assert.Null(hash);
    }

    [UnitTheory]
    [InlineData("ABCD-EFGH-JKMN-PQRU")]
    [InlineData("ABCD-EFGH-JKMN-PQR!")]
    [InlineData("ABCD-EFGH-JKMN-PQRé")]
    [InlineData("ABCD-EFGH-JKMN-PQRı")]
    public void GivenNonAsciiOrPunctuation_WhenDigested_ThenNull(string presented)
    {
        // Given / When
        var hash = InvitationCode.HashOf(presented);

        // Then
        Assert.Null(hash);
    }

    [UnitFact]
    public void GivenManyNewCodes_WhenGenerated_ThenAllHashesAreDistinct()
    {
        // Given / When
        var hashes = Enumerable.Range(0, 1000).Select(_ => InvitationCode.New().Hash).ToHashSet();

        // Then
        Assert.Equal(1000, hashes.Count);
    }
}
