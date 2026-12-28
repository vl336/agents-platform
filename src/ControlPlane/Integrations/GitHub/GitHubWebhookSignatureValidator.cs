using System.Security.Cryptography;
using System.Text;

namespace ControlPlane.Integrations.GitHub;

/// <summary>
/// Validates GitHub <c>X-Hub-Signature-256</c> webhook signatures using HMAC-SHA256
/// and constant-time comparison.
/// </summary>
public static class GitHubWebhookSignatureValidator
{
    private const string Prefix = "sha256=";

    public static bool Verify(ReadOnlySpan<byte> payload, string? signatureHeader, string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(signatureHeader))
        {
            return false;
        }

        var trimmed = signatureHeader.Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hexPart = trimmed[Prefix.Length..];
        if (hexPart.Length != 64)
        {
            return false;
        }

        byte[] providedHash;
        try
        {
            providedHash = Convert.FromHexString(hexPart);
        }
        catch (FormatException)
        {
            return false;
        }

        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var computedHash = HMACSHA256.HashData(keyBytes, payload);

        return CryptographicOperations.FixedTimeEquals(computedHash, providedHash);
    }

    public static string ComputeHeader(ReadOnlySpan<byte> payload, string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return Prefix + Convert.ToHexString(hash).ToLowerInvariant();
    }
}
