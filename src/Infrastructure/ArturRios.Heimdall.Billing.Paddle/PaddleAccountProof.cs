using System.Security.Cryptography;
using System.Text;

namespace ArturRios.Heimdall.Billing.Paddle;

/// <summary>
///     The proof a checkout carries beside the account's id in Paddle's custom data. Paddle's client token is public, so
///     anyone can open a checkout of their own naming any account id; only Heimdall, holding the webhook secret, can
///     compute the proof, so an event is attributed to the account it names only when the proof matches.
/// </summary>
/// <remarks>
///     The proof is the lowercase hex HMAC-SHA256 of the account's id (<c>D</c> format), keyed by a key derived from the
///     webhook secret: HMAC-SHA256 of <see cref="KeyLabel" /> under the secret. Deriving it keeps the secret's own MACs
///     and the proofs apart, and needs no setting of its own. Rotating the secret changes every proof, so a checkout
///     opened before the rotation and paid after it is recorded against no account.
/// </remarks>
public static class PaddleAccountProof
{
    /// <summary>The custom data field the proof is sent in.</summary>
    public const string Field = "customerAccountProof";

    private const string KeyLabel = "heimdall/customer-account-proof/v1";

    /// <summary>The proof of <paramref name="accountId" /> under <paramref name="webhookSecret" />.</summary>
    public static string For(Guid accountId, string webhookSecret) =>
        Convert.ToHexStringLower(Mac(accountId, webhookSecret));

    /// <summary>
    ///     Whether <paramref name="proof" /> is the proof of <paramref name="accountId" />, compared in constant time.
    ///     A missing, malformed or wrong proof is false; it never throws.
    /// </summary>
    public static bool Verifies(Guid accountId, string? proof, string webhookSecret)
    {
        if (string.IsNullOrEmpty(proof) || proof.Length != SHA256.HashSizeInBytes * 2)
        {
            return false;
        }

        byte[] given;

        try
        {
            given = Convert.FromHexString(proof);
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(given, Mac(accountId, webhookSecret));
    }

    private static byte[] Mac(Guid accountId, string webhookSecret)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(webhookSecret), Encoding.UTF8.GetBytes(KeyLabel));

        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(accountId.ToString("D")));
    }
}
