using System.Security.Cryptography;
using System.Text;

namespace ArturRios.Heimdall.Shared.Security;

/// <summary>A registration invitation code as issued: shown once, with the digest stored for it.</summary>
/// <param name="Display">The code as displayed, <c>XXXX-XXXX-XXXX-XXXX</c>.</param>
/// <param name="Hash">The lowercase hex SHA-256 of the canonical form, as stored.</param>
public sealed record IssuedInvitationCode(string Display, string Hash);

/// <summary>
///     The registration invitation code of FR-RI-09: ten random bytes (80 bits) as sixteen Crockford
///     base32 characters, displayed in four groups of four. Case, hyphens and whitespace are ignored
///     when one is presented, and O, I and L read as 0, 1 and 1. Only the unsalted SHA-256 of the
///     canonical form is stored, for the same reason as the recovery codes: 80 uniformly random bits
///     leave nothing for a salt to defend, and a deterministic digest allows a single indexed lookup.
///     It lives in Shared because both the Command and Query projects hash a presented code.
/// </summary>
public static class InvitationCode
{
    private const int Length = 16;
    private const int RandomBytes = 10;
    private const int GroupLength = 4;

    /// <summary>A fresh code with the digest to store for it.</summary>
    public static IssuedInvitationCode New()
    {
        Span<byte> random = stackalloc byte[RandomBytes];
        RandomNumberGenerator.Fill(random);

        var canonical = CrockfordBase32.Encode(random);
        var display = string.Join('-', Enumerable.Range(0, Length / GroupLength)
            .Select(group => canonical.Substring(group * GroupLength, GroupLength)));

        return new IssuedInvitationCode(display, Sha256Hex(canonical));
    }

    /// <summary>
    ///     The digest <paramref name="presented" /> is stored under, or <c>null</c> when it does not
    ///     canonicalise to sixteen alphabet characters and so matches nothing.
    /// </summary>
    public static string? HashOf(string? presented)
    {
        var canonical = CrockfordBase32.Canonicalise(presented);

        return canonical is { Length: Length } ? Sha256Hex(canonical) : null;
    }

    /// <summary>SHA-256 of <paramref name="value" />'s UTF-8 bytes as lowercase hex.</summary>
    public static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
