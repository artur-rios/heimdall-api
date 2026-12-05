using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ArturRios.Heimdall.Billing.Paddle;

/// <summary>Checks the <c>Paddle-Signature</c> header of a webhook request.</summary>
public static class PaddleSignature
{
    /// <summary>The header's name.</summary>
    public const string HeaderName = "Paddle-Signature";

    private static readonly TimeSpan s_tolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     Whether <paramref name="header"/> (<c>ts=&lt;unix&gt;;h1=&lt;hex&gt;[;h1=&lt;hex&gt;]</c>) signs <paramref name="body"/>
    ///     with <paramref name="secret"/>: some <c>h1</c> is the HMAC-SHA256 of <c>"{ts}:{body}"</c>, and <c>ts</c> is
    ///     within five minutes of <paramref name="now"/> either way. A header that cannot be parsed is invalid; this
    ///     never throws.
    /// </summary>
    public static bool IsValid(string? header, string body, string secret, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(header) || string.IsNullOrEmpty(secret))
        {
            return false;
        }

        string? timestamp = null;
        var signatures = new List<byte[]>();

        foreach (var part in header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);

            if (separator <= 0)
            {
                continue;
            }

            var key = part[..separator];
            var value = part[(separator + 1)..];

            if (key == "ts")
            {
                timestamp ??= value;
            }
            else if (key == "h1" && TryDecodeHex(value, out var bytes))
            {
                signatures.Add(bytes);
            }
        }

        if (timestamp is null
            || signatures.Count == 0
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return false;
        }

        var signedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);

        if ((now - signedAt).Duration() > s_tolerance)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}:{body}"));
        var valid = false;

        foreach (var signature in signatures)
        {
            // Every candidate is compared, whatever the earlier ones were.
            valid |= CryptographicOperations.FixedTimeEquals(expected, signature);
        }

        return valid;
    }

    private static bool TryDecodeHex(string value, out byte[] bytes)
    {
        try
        {
            bytes = Convert.FromHexString(value);

            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            bytes = [];

            return false;
        }
    }
}
