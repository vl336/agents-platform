using System.Security.Claims;
using System.Text;
using ControlPlane.RunnerChannel;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public sealed class RunnerTokenServiceTests
{
    private const string TestSigningKey = "test-signing-key-at-least-64-bytes-long-for-hs256-and-hs512-0123456789";
    private const string OtherSigningKey = "other-signing-key-at-least-32-bytes-long-987654";

    [Fact]
    public async Task IssueToken_RoundTripsClaimsViaJwtValidation_AndRejectsTampering()
    {
        var svc = CreateService();
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };

        var runId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var token = svc.IssueToken(runId, taskId, "agent-run-1");

        var validResult = await handler.ValidateTokenAsync(token, svc.CreateValidationParameters());
        Assert.True(validResult.IsValid);
        Assert.True(RunnerTokenClaims.TryFromPrincipal(new ClaimsPrincipal(validResult.ClaimsIdentity), out var claims));
        Assert.NotNull(claims);
        Assert.Equal(runId, claims!.RunId);
        Assert.Equal(taskId, claims.TaskId);
        Assert.Equal("agent-run-1", claims.PodName);

        // Default TTL is 90 days.
        var jwt = handler.ReadJsonWebToken(token);
        var ttl = jwt.ValidTo - jwt.ValidFrom;
        Assert.Equal(TimeSpan.FromSeconds(ProtocolConstants.DefaultTokenTtlSeconds), ttl);
        Assert.Equal(TimeSpan.FromDays(90), ttl);

        // Tampered signature must fail.
        var tampered = token[..^2] + (token[^2] == 'A' ? "BB" : "AA");
        var tamperedResult = await handler.ValidateTokenAsync(tampered, svc.CreateValidationParameters());
        Assert.False(tamperedResult.IsValid);

        var malformedResult = await handler.ValidateTokenAsync("not.a.jwt", svc.CreateValidationParameters());
        Assert.False(malformedResult.IsValid);
    }

    [Fact]
    public async Task IssueToken_RejectsWrongKeyIssuerAudienceAndAlgorithm()
    {
        var svc = CreateService();
        var otherSvc = new RunnerTokenService(
            Options.Create(new RunnerAuthOptions { SigningKey = OtherSigningKey }),
            NullLogger<RunnerTokenService>.Instance,
            new StubHostEnvironment(Environments.Development));

        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        var validationParams = svc.CreateValidationParameters();

        // Wrong signing key.
        var otherKeyToken = otherSvc.IssueToken(Guid.NewGuid(), Guid.NewGuid(), "agent-run-other");
        Assert.False((await handler.ValidateTokenAsync(otherKeyToken, validationParams)).IsValid);

        // Wrong issuer, wrong audience, and non-HS256 algorithm (HS512).
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var hs256 = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var hs512 = new SigningCredentials(key, SecurityAlgorithms.HmacSha512);
        var now = DateTime.UtcNow;

        var wrongIss = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "wrong-issuer",
            Audience = RunnerAuthenticationDefaults.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(5),
            SigningCredentials = hs256
        });
        Assert.False((await handler.ValidateTokenAsync(wrongIss, validationParams)).IsValid);

        var wrongAud = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = RunnerAuthenticationDefaults.Issuer,
            Audience = "wrong-audience",
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(5),
            SigningCredentials = hs256
        });
        Assert.False((await handler.ValidateTokenAsync(wrongAud, validationParams)).IsValid);

        var wrongAlg = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = RunnerAuthenticationDefaults.Issuer,
            Audience = RunnerAuthenticationDefaults.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(5),
            SigningCredentials = hs512
        });
        Assert.False((await handler.ValidateTokenAsync(wrongAlg, validationParams)).IsValid);
    }

    [Fact]
    public async Task IssueToken_ExpiredToken_IsRejectedByValidationParameters()
    {
        var pastClock = new FixedTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-10));
        var svc = new RunnerTokenService(
            Options.Create(new RunnerAuthOptions
            {
                SigningKey = TestSigningKey,
                TokenTtlSeconds = 60
            }),
            NullLogger<RunnerTokenService>.Instance,
            new StubHostEnvironment(Environments.Development),
            pastClock);

        var token = svc.IssueToken(Guid.NewGuid(), Guid.NewGuid(), "agent-run-expired");
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };

        var result = await handler.ValidateTokenAsync(token, svc.CreateValidationParameters());
        Assert.False(result.IsValid);
    }

    [Fact]
    public void TryFromPrincipal_RejectsMissingOrInvalidClaims()
    {
        Assert.False(RunnerTokenClaims.TryFromPrincipal(null, out _));
        Assert.False(RunnerTokenClaims.TryFromPrincipal(new ClaimsPrincipal(new ClaimsIdentity()), out _));

        var badSub = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(RunnerAuthenticationDefaults.RunIdClaim, "not-a-guid"),
            new Claim(RunnerAuthenticationDefaults.TaskIdClaim, Guid.NewGuid().ToString("D")),
            new Claim(RunnerAuthenticationDefaults.PodNameClaim, "pod-1")
        ]));
        Assert.False(RunnerTokenClaims.TryFromPrincipal(badSub, out _));

        var badTid = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(RunnerAuthenticationDefaults.RunIdClaim, Guid.NewGuid().ToString("D")),
            new Claim(RunnerAuthenticationDefaults.TaskIdClaim, "not-a-guid"),
            new Claim(RunnerAuthenticationDefaults.PodNameClaim, "pod-1")
        ]));
        Assert.False(RunnerTokenClaims.TryFromPrincipal(badTid, out _));

        var emptyPod = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(RunnerAuthenticationDefaults.RunIdClaim, Guid.NewGuid().ToString("D")),
            new Claim(RunnerAuthenticationDefaults.TaskIdClaim, Guid.NewGuid().ToString("D")),
            new Claim(RunnerAuthenticationDefaults.PodNameClaim, "   ")
        ]));
        Assert.False(RunnerTokenClaims.TryFromPrincipal(emptyPod, out _));
    }

    [Fact]
    public void Constructor_RejectsInvalidTtlShortKeyAndMissingKeyInProduction()
    {
        Assert.Throws<InvalidOperationException>(() => new RunnerTokenService(
            Options.Create(new RunnerAuthOptions { SigningKey = TestSigningKey, TokenTtlSeconds = 0 }),
            NullLogger<RunnerTokenService>.Instance));

        Assert.Throws<InvalidOperationException>(() => new RunnerTokenService(
            Options.Create(new RunnerAuthOptions { SigningKey = TestSigningKey, TokenTtlSeconds = -10 }),
            NullLogger<RunnerTokenService>.Instance));

        Assert.Throws<InvalidOperationException>(() => new RunnerTokenService(
            Options.Create(new RunnerAuthOptions { SigningKey = "too-short" }),
            NullLogger<RunnerTokenService>.Instance));

        var prevEnv = Environment.GetEnvironmentVariable("RUNNER_TOKEN_SIGNING_KEY");
        try
        {
            Environment.SetEnvironmentVariable("RUNNER_TOKEN_SIGNING_KEY", null);
            Assert.Throws<InvalidOperationException>(() => new RunnerTokenService(
                Options.Create(new RunnerAuthOptions { SigningKey = null }),
                NullLogger<RunnerTokenService>.Instance,
                new StubHostEnvironment(Environments.Production)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("RUNNER_TOKEN_SIGNING_KEY", prevEnv);
        }
    }

    private static RunnerTokenService CreateService(TimeProvider? clock = null) =>
        new(
            Options.Create(new RunnerAuthOptions { SigningKey = TestSigningKey }),
            NullLogger<RunnerTokenService>.Instance,
            new StubHostEnvironment(Environments.Development),
            clock);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubHostEnvironment(string envName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "ControlPlane";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
