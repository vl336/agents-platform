using ControlPlane.RunnerChannel;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTests.ControlPlane;

public sealed class RunnerTokenServiceTests
{
    private const string TestSigningKey = "test-signing-key-at-least-32-bytes-long-012345";

    [Fact]
    public void IssueAndValidateToken_RoundTripsClaimsAndRejectsTampering()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 20, 0, 0, TimeSpan.Zero));
        var svc = CreateService(clock);

        var runId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var token = svc.IssueToken(runId, taskId, "agent-run-1");

        Assert.True(svc.TryValidateToken(token, out var claims));
        Assert.NotNull(claims);
        Assert.Equal(runId, claims!.RunId);
        Assert.Equal(taskId, claims.TaskId);
        Assert.Equal("agent-run-1", claims.PodName);

        // Tampered signature must fail.
        var tampered = token[..^2] + (token[^2] == 'A' ? "BB" : "AA");
        Assert.False(svc.TryValidateToken(tampered, out _));
        Assert.False(svc.TryValidateToken("not.a.jwt", out _));
    }

    [Fact]
    public void TokenRotation_HandlesLostHeartbeatAckAndGraceWindow()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 20, 0, 0, TimeSpan.Zero));
        var svc = CreateService(clock);

        var runId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var token1 = svc.IssueToken(runId, taskId, "agent-run-1");

        Assert.True(svc.TryValidateToken(token1, out var claims1));

        // 5 minutes elapsed -> 10 minutes remaining (> 5m threshold) -> no rotation yet.
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(svc.TryRotateIfNeeded(claims1!));

        // 11 minutes elapsed -> 4 minutes remaining (<= 5m threshold) -> rotates.
        clock.Advance(TimeSpan.FromMinutes(6));
        var token2 = svc.TryRotateIfNeeded(claims1!);
        Assert.NotNull(token2);
        Assert.NotEqual(token1, token2);

        // Simulated lost HeartbeatAck: runner retries with old claims1 within grace window -> returns same token2.
        var token2Retry = svc.TryRotateIfNeeded(claims1!);
        Assert.Equal(token2, token2Retry);

        // Both old (within 60s grace) and new tokens are valid.
        Assert.True(svc.TryValidateToken(token1, out _));
        Assert.True(svc.TryValidateToken(token2!, out _));

        // After 61s grace window, old token is rejected while new token stays valid.
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.False(svc.TryValidateToken(token1, out _));
        Assert.True(svc.TryValidateToken(token2!, out _));
    }

    [Fact]
    public void MarkTerminal_AllowsRetryDuringGraceAndDisablesRotation()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 20, 0, 0, TimeSpan.Zero));
        var svc = CreateService(clock);

        var runId = Guid.NewGuid();
        var token = svc.IssueToken(runId, Guid.NewGuid(), "agent-run-term");
        Assert.True(svc.TryValidateToken(token, out var claims));

        svc.MarkTerminal(runId);

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(svc.TryValidateToken(token, out _));
        Assert.Null(svc.TryRotateIfNeeded(claims!));

        clock.Advance(TimeSpan.FromSeconds(35));
        Assert.False(svc.TryValidateToken(token, out _));
        Assert.False(svc.IsSessionAllowed(claims!));
    }

    [Fact]
    public void Revoke_ImmediatelyInvalidatesTokenAndOpenSession()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 20, 0, 0, TimeSpan.Zero));
        var svc = CreateService(clock);

        var runId = Guid.NewGuid();
        var token = svc.IssueToken(runId, Guid.NewGuid(), "agent-run-rev");
        Assert.True(svc.TryValidateToken(token, out var claims));

        svc.Revoke(runId);
        Assert.False(svc.TryValidateToken(token, out _));
        Assert.False(svc.IsSessionAllowed(claims!));
    }

    [Fact]
    public void Constructor_RejectsShortKeyAndMissingKeyInProduction()
    {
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

    private static RunnerTokenService CreateService(TimeProvider clock) =>
        new(
            Options.Create(new RunnerAuthOptions { SigningKey = TestSigningKey }),
            NullLogger<RunnerTokenService>.Instance,
            new StubHostEnvironment(Environments.Development),
            clock);

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class StubHostEnvironment(string envName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "ControlPlane";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
