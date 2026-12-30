using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

public static class RunnerAuthenticationDefaults
{
    public const string Issuer = "control-plane";
    public const string Audience = "pod-runner";
    public const string RunIdClaim = JwtRegisteredClaimNames.Sub;
    public const string TaskIdClaim = "tid";
    public const string PodNameClaim = "pod";
}

public sealed class RunnerAuthOptions
{
    public const string SectionName = "RunnerAuth";

    /// <summary>
    /// HMAC-SHA256 signing key (at least 32 UTF-8 bytes). Falls back to RUNNER_TOKEN_SIGNING_KEY env var.
    /// </summary>
    public string? SigningKey { get; set; }

    public int TokenTtlSeconds { get; set; } = ProtocolConstants.DefaultTokenTtlSeconds;
}

public sealed record RunnerTokenClaims(
    Guid RunId,
    Guid TaskId,
    string PodName)
{
    public static bool TryFromPrincipal(ClaimsPrincipal? user, out RunnerTokenClaims? claims)
    {
        claims = null;
        if (user is null)
        {
            return false;
        }

        var sub = user.FindFirstValue(RunnerAuthenticationDefaults.RunIdClaim);
        var tid = user.FindFirstValue(RunnerAuthenticationDefaults.TaskIdClaim);
        var pod = user.FindFirstValue(RunnerAuthenticationDefaults.PodNameClaim);

        if (!Guid.TryParse(sub, out var runId) ||
            !Guid.TryParse(tid, out var taskId) ||
            string.IsNullOrWhiteSpace(pod))
        {
            return false;
        }

        claims = new RunnerTokenClaims(runId, taskId, pod);
        return true;
    }
}

public interface IRunnerTokenService
{
    string IssueToken(Guid runId, Guid taskId, string podName);

    TokenValidationParameters CreateValidationParameters();
}

/// <summary>
/// Issues HS256 JWT Runner Tokens and exposes standard <see cref="TokenValidationParameters"/>
/// for ASP.NET Core JwtBearer authentication per ADR-002 §2.
/// </summary>
public sealed class RunnerTokenService : IRunnerTokenService
{
    private static readonly JsonWebTokenHandler TokenHandler = new();

    private readonly SymmetricSecurityKey _signingKey;
    private readonly SigningCredentials _signingCredentials;
    private readonly RunnerAuthOptions _options;
    private readonly TimeProvider _timeProvider;

    public RunnerTokenService(
        IOptions<RunnerAuthOptions> optionsAccessor,
        ILogger<RunnerTokenService> logger,
        IHostEnvironment? environment = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(optionsAccessor);
        ArgumentNullException.ThrowIfNull(logger);

        _options = optionsAccessor.Value;
        if (_options.TokenTtlSeconds <= 0)
        {
            throw new InvalidOperationException(
                $"RunnerAuth:TokenTtlSeconds must be positive (got {_options.TokenTtlSeconds}).");
        }

        _timeProvider = timeProvider ?? TimeProvider.System;

        var signingKeyBytes = ResolveSigningKeyBytes(_options.SigningKey, logger, environment);
        _signingKey = new SymmetricSecurityKey(signingKeyBytes);
        _signingCredentials = new SigningCredentials(_signingKey, SecurityAlgorithms.HmacSha256);
    }

    public TokenValidationParameters CreateValidationParameters() => new()
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = _signingKey,
        ValidateIssuer = true,
        ValidIssuer = RunnerAuthenticationDefaults.Issuer,
        ValidateAudience = true,
        ValidAudience = RunnerAuthenticationDefaults.Audience,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        RequireSignedTokens = true,
        ClockSkew = TimeSpan.Zero,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
    };

    public string IssueToken(Guid runId, Guid taskId, string podName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(podName);

        var now = _timeProvider.GetUtcNow();
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = RunnerAuthenticationDefaults.Issuer,
            Audience = RunnerAuthenticationDefaults.Audience,
            Claims = new Dictionary<string, object>
            {
                [RunnerAuthenticationDefaults.RunIdClaim] = runId.ToString("D"),
                [RunnerAuthenticationDefaults.TaskIdClaim] = taskId.ToString("D"),
                [RunnerAuthenticationDefaults.PodNameClaim] = podName
            },
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.AddSeconds(_options.TokenTtlSeconds).UtcDateTime,
            SigningCredentials = _signingCredentials
        };

        return TokenHandler.CreateToken(descriptor);
    }

    private static byte[] ResolveSigningKeyBytes(
        string? configuredKey,
        ILogger<RunnerTokenService> logger,
        IHostEnvironment? environment)
    {
        var rawKey = string.IsNullOrWhiteSpace(configuredKey)
            ? Environment.GetEnvironmentVariable("RUNNER_TOKEN_SIGNING_KEY")
            : configuredKey;

        if (string.IsNullOrWhiteSpace(rawKey))
        {
            if (environment is not null && !environment.IsDevelopment())
            {
                throw new InvalidOperationException(
                    "RUNNER_TOKEN_SIGNING_KEY (or RunnerAuth:SigningKey) must be configured in non-Development environments.");
            }

            logger.LogWarning("RUNNER_TOKEN_SIGNING_KEY is not configured; using an ephemeral random signing key (Development only).");
            return RandomNumberGenerator.GetBytes(32);
        }

        var bytes = Encoding.UTF8.GetBytes(rawKey);
        if (bytes.Length < 32)
        {
            throw new InvalidOperationException(
                $"RUNNER_TOKEN_SIGNING_KEY must be at least 32 UTF-8 bytes (got {bytes.Length}).");
        }

        return bytes;
    }
}
