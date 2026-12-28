using System.Text.RegularExpressions;
using Shared.Protocol;

namespace PodRunner.Harness;

public enum AgyErrorKind
{
    Unknown = 0,
    NeedsReauth = 1,
    QuotaExceeded = 2
}

/// <summary>
/// Classifies Antigravity CLI (<c>agy</c>) authorization and quota errors and sanitizes
/// error text before logging or reporting to ControlPlane.
/// </summary>
public static partial class AgyAuthErrorClassifier
{
    private static readonly string[] NeedsReauthMarkers =
    [
        "401",
        "403",
        "invalid_grant",
        "invalid_client",
        "access_denied",
        "unauthorized",
        "unauthenticated",
        "not signed in",
        "token expired",
        "token has been expired or revoked",
        "reauthentication required",
        "re-authenticate",
        "invalid authorization code",
        "login required",
        "credentials expired"
    ];

    private static readonly string[] QuotaMarkers =
    [
        "429",
        "resource_exhausted",
        "quota exceeded",
        "rate limit",
        "too many requests"
    ];

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?i)(code|token|secret|key|password)=([^&\s]+)", RegexOptions.Compiled)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.Compiled)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?i)(""(?:access_token|refresh_token|id_token|client_secret|authorization_code)""\s*:\s*"")[^""]*("")", RegexOptions.Compiled)]
    private static partial Regex JsonSecretRegex();

    public static AgyErrorKind Classify(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return AgyErrorKind.Unknown;
        }

        foreach (var marker in NeedsReauthMarkers)
        {
            if (output.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return AgyErrorKind.NeedsReauth;
            }
        }

        foreach (var marker in QuotaMarkers)
        {
            if (output.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return AgyErrorKind.QuotaExceeded;
            }
        }

        return AgyErrorKind.Unknown;
    }

    public static string? ToProtocolErrorCode(AgyErrorKind kind) => kind switch
    {
        AgyErrorKind.NeedsReauth => ProtocolErrorCodes.NeedsReauth,
        AgyErrorKind.QuotaExceeded => ProtocolErrorCodes.QuotaExceeded,
        _ => null
    };

    public static string SanitizeErrorMessage(string? raw, string fallback, int maxLength = 320)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var cleaned = QuerySecretRegex().Replace(raw, "$1=[REDACTED]");
        cleaned = BearerTokenRegex().Replace(cleaned, "$1[REDACTED]");
        cleaned = JsonSecretRegex().Replace(cleaned, "$1[REDACTED]$2");
        cleaned = UrlRegex().Replace(cleaned, match =>
        {
            if (Uri.TryCreate(match.Value, UriKind.Absolute, out var uri))
            {
                return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
            }

            return "[URL]";
        });

        cleaned = string.Join(
            ' ',
            cleaned.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return fallback;
        }

        return cleaned.Length <= maxLength
            ? cleaned
            : cleaned[..maxLength] + "...";
    }
}
