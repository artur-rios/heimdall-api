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

    [UnitFact]
    public void GivenACodeInLowerCaseWithSpacesAndOForZero_WhenDigested_ThenItMatchesTheIssuedDigest()
    {
        // Given
        var issued = InvitationCode.New();
        var typed = " " + issued.Display.ToLowerInvariant().Replace('0', 'o').Replace('1', 'l').Replace("-", " - ") + " ";

        // When
        var hash = InvitationCode.HashOf(typed);

        // Then
        Assert.Equal(issued.Hash, hash);
        Assert.Equal(issued.Hash, InvitationCode.HashOf(issued.Display.Replace("-", "")));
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
