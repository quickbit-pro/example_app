using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NeoBanking.Api.Support.Tandem;

public static class TandemWebhookSignature
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Checks an X-Tandem-Signature-256 header ("t=&lt;unix seconds&gt;,v1=&lt;hex&gt;"). Tandem signs
    /// "&lt;t&gt;.&lt;raw body&gt;" with HMAC-SHA256, keyed with the whole signing secret, prefix included.
    /// </summary>
    public static bool IsValid(string rawBody, string? header, string? signingSecret, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(header) || string.IsNullOrWhiteSpace(signingSecret)) return false;
        string? timestamp = null, signature = null;
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0) continue;
            var value = part[(separator + 1)..];
            if (part.AsSpan(0, separator).SequenceEqual("t")) timestamp = value;
            else if (part.AsSpan(0, separator).SequenceEqual("v1")) signature = value;
        }
        if (timestamp is null || signature is null ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        // Each delivery attempt is signed afresh, so an old timestamp is a replay, not a slow retry.
        if (Math.Abs(now.ToUnixTimeSeconds() - seconds) > Tolerance.TotalSeconds) return false;

        byte[] received;
        try { received = Convert.FromHexString(signature); }
        catch (FormatException) { return false; }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret), Encoding.UTF8.GetBytes($"{timestamp}.{rawBody}"));
        return CryptographicOperations.FixedTimeEquals(received, expected);
    }

    public static string Sign(string rawBody, string signingSecret, DateTimeOffset now)
    {
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret), Encoding.UTF8.GetBytes($"{timestamp}.{rawBody}"));
        return $"t={timestamp},v1={Convert.ToHexStringLower(digest)}";
    }
}
