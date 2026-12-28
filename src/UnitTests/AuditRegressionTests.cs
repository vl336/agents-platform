using ControlPlane.RunnerChannel;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PodRunner.Harness;
using Shared.Protocol;

namespace UnitTests;

public sealed class AuditRegressionTests
{
    private const string TestSigningKey = "test-signing-key-at-least-32-bytes-long-012345";

    [Fact]
    public void RunnerTokenService_DoesNotEvictTerminalTokenBeforeJwtExpiry()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var svc = new RunnerTokenService(
            Options.Create(new RunnerAuthOptions { SigningKey = TestSigningKey }),
            NullLogger<RunnerTokenService>.Instance,
            new StubHostEnvironment(Environments.Development),
            clock);

        var runId = Guid.NewGuid();
        var token = svc.IssueToken(runId, Guid.NewGuid(), "agent-run-terminal-evict");
        Assert.True(svc.TryValidateToken(token, out _));

        // Mark terminal after 1 minute (TerminalGraceUntil = t+2m, JWT exp = t+15m).
        clock.Advance(TimeSpan.FromMinutes(1));
        svc.MarkTerminal(runId);

        // Advance to t+8m (> TerminalGraceUntil + 5m, but still < JWT exp t+15m) and trigger eviction (>256 entries).
        clock.Advance(TimeSpan.FromMinutes(7));
        for (var i = 0; i < 270; i++)
        {
            svc.IssueToken(Guid.NewGuid(), Guid.NewGuid(), $"agent-run-fill-{i}");
        }

        // Terminal token MUST still be rejected because its JWT is unexpired.
        Assert.False(svc.TryValidateToken(token, out _));
    }

    [Fact]
    public void AgyStreamJsonParser_PreservesWhitespaceOnlyStreamingDeltas()
    {
        var spaceLine = """{"type":"content_block_delta","delta":{"type":"text_delta","text":" "}}""";
        var newlineLine = """{"type":"content_block_delta","delta":{"type":"text_delta","text":"\n"}}""";

        var parsedSpace = AgyStreamJsonParser.ParseLine(spaceLine);
        var parsedNewline = AgyStreamJsonParser.ParseLine(newlineLine);

        Assert.NotNull(parsedSpace);
        Assert.NotNull(parsedNewline);

        Assert.Equal(AgyStreamEventKind.AssistantText, parsedSpace!.Kind);
        Assert.True(parsedSpace.IsDelta);
        Assert.Equal(" ", parsedSpace.Text);

        Assert.Equal(AgyStreamEventKind.AssistantText, parsedNewline!.Kind);
        Assert.True(parsedNewline.IsDelta);
        Assert.Equal("\n", parsedNewline.Text);
    }

    [Fact]
    public void AgyAuthErrorClassifier_RedactsQueryCodeWithoutRedactingStatusCode()
    {
        var raw = "HTTP status code=401 on https://example.com/cb?code=4/0ASecretCode&token=tok123";
        var redacted = AgyAuthErrorClassifier.RedactSecrets(raw);

        Assert.Contains("status code=401", redacted);
        Assert.DoesNotContain("4/0ASecretCode", redacted);
        Assert.DoesNotContain("tok123", redacted);
        Assert.Contains("?code=[REDACTED]", redacted);
        Assert.Contains("token=[REDACTED]", redacted);
    }

    [Fact]
    public void AuthCodeCommand_ToString_RedactsCode()
    {
        var cmd = new AuthCodeCommand(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "super-secret-oauth-code-999",
            DateTimeOffset.UtcNow);

        var formatted = cmd.ToString();
        Assert.DoesNotContain("super-secret-oauth-code-999", formatted);
        Assert.Contains("[REDACTED]", formatted);
    }

    [Theory]
    [InlineData(RunStatus.Cancelling, RunStatus.Cancelling, true)]
    [InlineData(RunStatus.Cancelling, RunStatus.Completed, true)]
    [InlineData(RunStatus.Cancelling, RunStatus.Cancelled, true)]
    [InlineData(RunStatus.Cancelling, RunStatus.Failed, true)]
    [InlineData(RunStatus.Cancelling, RunStatus.TimedOut, true)]
    [InlineData(RunStatus.Cancelling, RunStatus.Running, false)]
    public void RunnerEventProcessor_IsValidTransition_AllowsIdempotentCancellingAndCompletedRace(
        RunStatus from,
        RunStatus to,
        bool expected)
    {
        Assert.Equal(expected, RunnerEventProcessor.IsValidTransition(from, to));
    }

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
