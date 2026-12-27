using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

public sealed class RunnerAuthOptions
{
    public const string SectionName = "RunnerAuth";

    /// <summary>
    /// HMAC-SHA256 signing key (at least 32 UTF-8 bytes). Falls back to RUNNER_TOKEN_SIGNING_KEY env var.
    /// </summary>
    public string? SigningKey { get; set; }

    public int TokenTtlSeconds { get; set; } = ProtocolConstants.DefaultTokenTtlSeconds;

    public int RotationThresholdSeconds { get; set; } = ProtocolConstants.TokenRotationThresholdSeconds;

    public int PreviousTokenGraceSeconds { get; set; } = ProtocolConstants.PreviousTokenGraceSeconds;

    public int TerminalRetryGraceSeconds { get; set; } = ProtocolConstants.TerminalRetryGraceSeconds;
}

public sealed record RunnerTokenClaims(
    Guid RunId,
    Guid TaskId,
    string PodName,
    Guid Jti,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt);

public interface IRunnerTokenService
{
    string IssueToken(Guid runId, Guid taskId, string podName);

    bool TryValidateToken(string token, out RunnerTokenClaims? claims);

    string? TryRotateIfNeeded(RunnerTokenClaims currentClaims);

    void MarkTerminal(Guid runId);

    void Revoke(Guid runId);
}

/// <summary>
/// Issues, validates, rotates, and revokes HS256 JWT Runner Tokens per ADR-002 §2.
/// </summary>
public sealed class RunnerTokenService : IRunnerTokenService
{
    private static readonly string EncodedHeader = Base64UrlEncode("""{"alg":"HS256","typ":"JWT"}"""u8.ToArray());

    private readonly byte[] _signingKeyBytes;
    private readonly RunnerAuthOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<Guid, RunTokenState> _states = new();

    public RunnerTokenService(
        IOptions<RunnerAuthOptions> optionsAccessor,
        ILogger<RunnerTokenService> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(optionsAccessor);
        ArgumentNullException.ThrowIfNull(logger);

        _options = optionsAccessor.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;

        var rawKey = _options.SigningKey;
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            rawKey = Environment.GetEnvironmentVariable("RUNNER_TOKEN_SIGNING_KEY");
        }

        if (string.IsNullOrWhiteSpace(rawKey))
        {
            // Ephemeral dev fallback when no key is configured (e.g. local Aspire/tests).
            _signingKeyBytes = RandomNumberGenerator.GetBytes(32);
            logger.LogWarning("RUNNER_TOKEN_SIGNING_KEY is not configured; using an ephemeral random signing key.");
        }
        else
        {
            var bytes = Encoding.UTF8.GetBytes(rawKey);
            if (bytes.Length < 32)
            {
                throw new InvalidOperationException(
                    $"RUNNER_TOKEN_SIGNING_KEY must be at least 32 UTF-8 bytes (got {bytes.Length}).");
            }

            _signingKeyBytes = bytes;
        }
    }

    public string IssueToken(Guid runId, Guid taskId, string podName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(podName);

        var now = _timeProvider.GetUtcNow();
        var exp = now.AddSeconds(_options.TokenTtlSeconds);
        var jti = Guid.NewGuid();

        var state = _states.GetOrAdd(runId, _ => new RunTokenState());
        lock (state.Sync)
        {
            state.Revoked = false;
            state.TerminalGraceUntil = null;
            state.ActiveJti = jti;
            state.ActiveExpiresAt = exp;
            state.PreviousJti = null;
            state.PreviousGraceUntil = null;
        }

        return CreateJwt(new RunnerTokenClaims(runId, taskId, podName, jti, now, exp));
    }

    public bool TryValidateToken(string token, out RunnerTokenClaims? claims)
    {
        claims = null;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var parts = token.Split('.');
        if (parts.Length != 3 || !string.Equals(parts[0], EncodedHeader, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] providedSig;
        byte[] payloadBytes;
        try
        {
            providedSig = Base64UrlDecode(parts[2]);
            payloadBytes = Base64UrlDecode(parts[1]);
        }
        catch (FormatException)
        {
            return false;
        }

        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var expectedSig = HMACSHA256.HashData(_signingKeyBytes, signingInput);
        if (!CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
        {
            return false;
        }

        JwtPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<JwtPayload>(payloadBytes);
        }
        catch (JsonException)
        {
            return false;
        }

        if (payload is null ||
            !Guid.TryParse(payload.Sub, out var runId) ||
            !Guid.TryParse(payload.Tid, out var taskId) ||
            !Guid.TryParse(payload.Jti, out var jti) ||
            string.IsNullOrWhiteSpace(payload.Pod))
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(payload.Iat);
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(payload.Exp);
        if (now >= expiresAt)
        {
            return false;
        }

        if (_states.TryGetValue(runId, out var state))
        {
            lock (state.Sync)
            {
                if (state.Revoked)
                {
                    return false;
                }

                if (state.TerminalGraceUntil.HasValue && now > state.TerminalGraceUntil.Value)
                {
                    return false;
                }

                var isActive = state.ActiveJti == jti;
                var isWithinPreviousGrace = state.PreviousJti == jti &&
                                            state.PreviousGraceUntil.HasValue &&
                                            now <= state.PreviousGraceUntil.Value;

                if (!isActive && !isWithinPreviousGrace)
                {
                    return false;
                }
            }
        }

        claims = new RunnerTokenClaims(runId, taskId, payload.Pod, jti, issuedAt, expiresAt);
        return true;
    }

    public string? TryRotateIfNeeded(RunnerTokenClaims currentClaims)
    {
        ArgumentNullException.ThrowIfNull(currentClaims);

        var now = _timeProvider.GetUtcNow();
        var remaining = currentClaims.ExpiresAt - now;
        if (remaining > TimeSpan.FromSeconds(_options.RotationThresholdSeconds))
        {
            return null;
        }

        var state = _states.GetOrAdd(currentClaims.RunId, _ => new RunTokenState
        {
            ActiveJti = currentClaims.Jti,
            ActiveExpiresAt = currentClaims.ExpiresAt
        });

        Guid newJti;
        DateTimeOffset newExp;
        lock (state.Sync)
        {
            if (state.Revoked || state.TerminalGraceUntil.HasValue)
            {
                return null;
            }

            // If already rotated recently, return a token only when the active token itself is near expiry.
            if (state.ActiveJti != currentClaims.Jti &&
                state.ActiveExpiresAt - now > TimeSpan.FromSeconds(_options.RotationThresholdSeconds))
            {
                return null;
            }

            newJti = Guid.NewGuid();
            newExp = now.AddSeconds(_options.TokenTtlSeconds);
            state.PreviousJti = state.ActiveJti;
            state.PreviousGraceUntil = now.AddSeconds(_options.PreviousTokenGraceSeconds);
            state.ActiveJti = newJti;
            state.ActiveExpiresAt = newExp;
        }

        return CreateJwt(new RunnerTokenClaims(
            currentClaims.RunId,
            currentClaims.TaskId,
            currentClaims.PodName,
            newJti,
            now,
            newExp));
    }

    public void MarkTerminal(Guid runId)
    {
        var now = _timeProvider.GetUtcNow();
        var state = _states.GetOrAdd(runId, _ => new RunTokenState());
        lock (state.Sync)
        {
            state.TerminalGraceUntil ??= now.AddSeconds(_options.TerminalRetryGraceSeconds);
        }
    }

    public void Revoke(Guid runId)
    {
        var state = _states.GetOrAdd(runId, _ => new RunTokenState());
        lock (state.Sync)
        {
            state.Revoked = true;
        }
    }

    private string CreateJwt(RunnerTokenClaims claims)
    {
        var payload = new JwtPayload
        {
            Sub = claims.RunId.ToString("D"),
            Tid = claims.TaskId.ToString("D"),
            Pod = claims.PodName,
            Jti = claims.Jti.ToString("D"),
            Iat = claims.IssuedAt.ToUnixTimeSeconds(),
            Exp = claims.ExpiresAt.ToUnixTimeSeconds()
        };

        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(payload);
        var encodedPayload = Base64UrlEncode(payloadJson);
        var signingInput = Encoding.ASCII.GetBytes($"{EncodedHeader}.{encodedPayload}");
        var sig = HMACSHA256.HashData(_signingKeyBytes, signingInput);

        return $"{EncodedHeader}.{encodedPayload}.{Base64UrlEncode(sig)}";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 0: break;
            default: throw new FormatException("Invalid Base64Url length.");
        }

        return Convert.FromBase64String(s);
    }

    private sealed class RunTokenState
    {
        public object Sync { get; } = new();
        public Guid ActiveJti { get; set; }
        public DateTimeOffset ActiveExpiresAt { get; set; }
        public Guid? PreviousJti { get; set; }
        public DateTimeOffset? PreviousGraceUntil { get; set; }
        public DateTimeOffset? TerminalGraceUntil { get; set; }
        public bool Revoked { get; set; }
    }

    private sealed class JwtPayload
    {
        [System.Text.Json.Serialization.JsonPropertyName("sub")]
        public string Sub { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("tid")]
        public string Tid { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("pod")]
        public string Pod { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("jti")]
        public string Jti { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("iat")]
        public long Iat { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("exp")]
        public long Exp { get; set; }
    }
}
