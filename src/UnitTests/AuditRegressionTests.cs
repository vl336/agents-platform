using ControlPlane.RunnerChannel;
using PodRunner.Harness;
using Shared.Protocol;

namespace UnitTests;

public sealed class AuditRegressionTests
{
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
}
