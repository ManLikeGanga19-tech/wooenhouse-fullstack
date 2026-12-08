using System.Security.Cryptography;
using System.Text;

namespace WoodenHousesAPI.Services;

/// <summary>
/// Verifies Resend webhooks, which are signed the Svix way:
/// base64(HMAC-SHA256(key, "{id}.{timestamp}.{rawBody}")), where key is the
/// base64 part of the "whsec_…" secret. The signature header is a
/// space-separated list of "v1,&lt;sig&gt;" entries (several during a secret roll).
/// </summary>
public static class WebhookSignature
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    public static bool Verify(
        string secret, string? id, string? timestamp, string? signatureHeader, string body, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrEmpty(id) ||
            string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(signatureHeader))
            return false;

        // Reject replays of an old (or far-future) delivery
        if (!long.TryParse(timestamp, out var unix)) return false;
        if ((now - DateTimeOffset.FromUnixTimeSeconds(unix)).Duration() > Tolerance) return false;

        byte[] key;
        try { key = Convert.FromBase64String(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret); }
        catch (FormatException) { return false; }

        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}"));

        foreach (var entry in signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var comma = entry.IndexOf(',');
            if (comma < 0 || entry[..comma] != "v1") continue;
            byte[] given;
            try { given = Convert.FromBase64String(entry[(comma + 1)..]); }
            catch (FormatException) { continue; }
            if (CryptographicOperations.FixedTimeEquals(given, expected)) return true;
        }
        return false;
    }
}
