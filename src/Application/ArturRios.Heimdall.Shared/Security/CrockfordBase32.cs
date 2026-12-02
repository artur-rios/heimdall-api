using System.Text;

namespace ArturRios.Heimdall.Shared.Security;

/// <summary>
///     Crockford's base32 as the one-time codes of this API use it: the encoder and the normaliser a
///     presented code goes through. Shared by the second-factor recovery codes and the registration
///     invitation codes, so both read a typed code the same way.
/// </summary>
public static class CrockfordBase32
{
    /// <summary>Crockford's base32 alphabet: each character carries five bits.</summary>
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private const int BitsPerCharacter = 5;

    /// <summary>
    ///     <paramref name="bytes" /> in <see cref="Alphabet" />, five bits a character, most
    ///     significant first.
    /// </summary>
    /// <exception cref="ArgumentException">The length is not a multiple of five bytes.</exception>
    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length % 5 != 0)
        {
            throw new ArgumentException("Base32 without padding needs a multiple of five bytes.", nameof(bytes));
        }

        var code = new StringBuilder(bytes.Length * 8 / BitsPerCharacter);
        var buffer = 0;
        var bits = 0;

        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;

            while (bits >= BitsPerCharacter)
            {
                bits -= BitsPerCharacter;
                code.Append(Alphabet[(buffer >> bits) & 0b11111]);
            }
        }

        return code.ToString();
    }

    /// <summary>
    ///     <paramref name="presented" /> without hyphens and whitespace, upper-cased, or <c>null</c>
    ///     when it is null or holds a non-ASCII character (upper-casing one could turn it into a
    ///     letter that is in the alphabet, a dotless i into I, say).
    /// </summary>
    public static string? Strip(string? presented)
    {
        if (presented is null)
        {
            return null;
        }

        var stripped = new StringBuilder(presented.Length);

        foreach (var character in presented)
        {
            if (character == '-' || char.IsWhiteSpace(character))
            {
                continue;
            }

            if (!char.IsAscii(character))
            {
                return null;
            }

            stripped.Append(char.ToUpperInvariant(character));
        }

        return stripped.ToString();
    }

    /// <summary>
    ///     The canonical form of <paramref name="presented" />: stripped (see <see cref="Strip" />),
    ///     Crockford's decode aliases applied (O reads as 0, I and L as 1), or <c>null</c> when
    ///     anything falls outside <see cref="Alphabet" /> (a U, say).
    /// </summary>
    public static string? Canonicalise(string? presented)
    {
        var stripped = Strip(presented);

        return stripped is null ? null : CanonicaliseStripped(stripped);
    }

    /// <summary><see cref="Canonicalise" /> for text already through <see cref="Strip" />.</summary>
    public static string? CanonicaliseStripped(string stripped)
    {
        var canonical = new StringBuilder(stripped.Length);

        foreach (var character in stripped)
        {
            var decoded = character switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                _ => character
            };

            if (!Alphabet.Contains(decoded))
            {
                return null;
            }

            canonical.Append(decoded);
        }

        return canonical.ToString();
    }
}
