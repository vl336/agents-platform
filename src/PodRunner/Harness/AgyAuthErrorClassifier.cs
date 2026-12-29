using System.Globalization;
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
        "invalid_grant",
        "invalid_client",
        "access_denied",
        "unauthorized",
        "unauthenticated",
        "forbidden",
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
        "resource_exhausted",
        "quota exceeded",
        "rate limit",
        "too many requests"
    ];

    [GeneratedRegex(@"(?i)(?:http(?:/\d(?:\.\d)?)?|status(?:\s+code)?|error|code)\s*[:=]?\s*(?:401|403)\b", RegexOptions.Compiled)]
    private static partial Regex HttpAuthStatusRegex();

    [GeneratedRegex(@"(?i)(?:http(?:/\d(?:\.\d)?)?|status(?:\s+code)?|error|code)\s*[:=]?\s*429\b", RegexOptions.Compiled)]
    private static partial Regex HttpQuotaStatusRegex();

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?i)((?<=[?&])code|token|secret|key|password)=([^&\s]+)", RegexOptions.Compiled)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.Compiled)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?i)(""(?:access_token|refresh_token|id_token|client_secret|authorization_code)""\s*:\s*"")[^""]*("")", RegexOptions.Compiled)]
    private static partial Regex JsonSecretRegex();

    [GeneratedRegex(@"\bya29\.[A-Za-z0-9\-._~+/]+=*", RegexOptions.Compiled)]
    private static partial Regex GoogleAccessTokenRegex();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b", RegexOptions.Compiled)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"(?i)(?:retry[-_\s]?after|try\s+again\s+in|reset[s]?\s+in)\s*[:=]?\s*(\d+)\s*(ms|msec|millisecond|milliseconds|s|sec|secs|second|seconds|m|min|mins|minute|minutes|h|hr|hrs|hour|hours)?\b", RegexOptions.Compiled)]
    private static partial Regex RelativeRetryAfterRegex();

    [GeneratedRegex(@"(?i)(?:reset[s]?\s+at|retry[-_\s]?after|until)\s*[:=]?\s*(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2}))", RegexOptions.Compiled)]
    private static partial Regex IsoTimestampRetryAfterRegex();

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

        if (HttpAuthStatusRegex().IsMatch(output))
        {
            return AgyErrorKind.NeedsReauth;
        }

        foreach (var marker in QuotaMarkers)
        {
            if (output.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return AgyErrorKind.QuotaExceeded;
            }
        }

        if (HttpQuotaStatusRegex().IsMatch(output))
        {
            return AgyErrorKind.QuotaExceeded;
        }

        return AgyErrorKind.Unknown;
    }

    public static string? ToProtocolErrorCode(AgyErrorKind kind) => kind switch
    {
        AgyErrorKind.NeedsReauth => ProtocolErrorCodes.NeedsReauth,
        AgyErrorKind.QuotaExceeded => ProtocolErrorCodes.QuotaExceeded,
        _ => null
    };

    public static string RedactSecrets(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return raw;
        }

        var cleaned = QuerySecretRegex().Replace(raw, "$1=[REDACTED]");
        cleaned = BearerTokenRegex().Replace(cleaned, "$1[REDACTED]");
        cleaned = JsonSecretRegex().Replace(cleaned, "$1[REDACTED]$2");
        cleaned = GoogleAccessTokenRegex().Replace(cleaned, "[REDACTED]");
        cleaned = GitHubTokenRegex().Replace(cleaned, "[REDACTED]");
        return cleaned;
    }

    public static string SanitizeErrorMessage(string? raw, string fallback, int maxLength = 320)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var cleaned = RedactSecrets(raw);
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

    /// <summary>
    /// Attempts to extract a quota reset / retry-after timestamp from CLI error output.
    /// Supports ISO-8601 timestamps and relative durations (e.g. "retry-after: 120", "try again in 15m").
    /// </summary>
    public static DateTimeOffset? TryParseRetryAfter(string? output, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var isoMatch = IsoTimestampRetryAfterRegex().Match(output);
        if (isoMatch.Success)
        {
            if (DateTimeOffset.TryParse(
                    isoMatch.Groups[1].Value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedTimestamp) &&
                parsedTimestamp > now)
            {
                var maxFuture = now.AddHours(24);
                return parsedTimestamp <= maxFuture ? parsedTimestamp : maxFuture;
            }

            // Do not fall through to relative regex (which could misparse the year as seconds).
            return null;
        }

        var relMatch = RelativeRetryAfterRegex().Match(output);
        if (relMatch.Success &&
            long.TryParse(relMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) &&
            amount > 0)
        {
            var unit = relMatch.Groups[2].Value.ToLowerInvariant();
            TimeSpan delay;
            switch (unit)
            {
                case "ms" or "msec" or "millisecond" or "milliseconds":
                    delay = TimeSpan.FromMilliseconds(Math.Min(amount, 86_400_000L));
                    if (delay < TimeSpan.FromSeconds(1))
                    {
                        delay = TimeSpan.FromSeconds(1);
                    }
                    break;
                case "m" or "min" or "mins" or "minute" or "minutes":
                    delay = TimeSpan.FromMinutes(Math.Min(amount, 24L * 60L));
                    break;
                case "h" or "hr" or "hrs" or "hour" or "hours":
                    delay = TimeSpan.FromHours(Math.Min(amount, 24L));
                    break;
                default:
                    delay = TimeSpan.FromSeconds(Math.Min(amount, 24L * 3600L));
                    break;
            }

            return now + delay;
        }

        return null;
    }
}
