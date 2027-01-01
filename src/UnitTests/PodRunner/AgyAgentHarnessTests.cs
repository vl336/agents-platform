using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Harness;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class AgyAgentHarnessTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"agy-harness-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void StreamJsonParser_FormatsUserTurnAndParsesStreamEvents()
    {
        var ndjson = AgyStreamJsonParser.FormatUserTurnNdjson("Fix the bug\nwith tests");
        Assert.DoesNotContain('\n', ndjson);
        Assert.Contains("\"event\":\"user\"", ndjson, StringComparison.Ordinal);

        var agyResultOkEvt = AgyStreamJsonParser.ParseLine("""{"event":"result","result":{"conversation_id":"abc","status":"SUCCESS","response":"Done via event envelope"}}""");
        Assert.NotNull(agyResultOkEvt);
        Assert.Equal(AgyStreamEventKind.TurnResult, agyResultOkEvt!.Kind);
        Assert.False(agyResultOkEvt.IsError);
        Assert.Equal("Done via event envelope", agyResultOkEvt.Text);
        Assert.Equal("abc", agyResultOkEvt.SessionId);

        var initEvt = AgyStreamJsonParser.ParseLine("""{"event":"init","session_id":"sess-42","message":"initialized"}""");
        Assert.NotNull(initEvt);
        Assert.Equal(AgyStreamEventKind.ProgressLog, initEvt!.Kind);
        Assert.Equal("sess-42", initEvt.SessionId);

        var assistantSessionEvt = AgyStreamJsonParser.ParseLine("""{"event":"assistant","conversation_id":"conv-early-7","message":{"content":"Working"}}""");
        Assert.NotNull(assistantSessionEvt);
        Assert.Equal(AgyStreamEventKind.AssistantText, assistantSessionEvt!.Kind);
        Assert.Equal("conv-early-7", assistantSessionEvt.SessionId);

        var unknownSessionEvt = AgyStreamJsonParser.ParseLine("""{"event":"session_started","conversationId":"conv-started-9"}""");
        Assert.NotNull(unknownSessionEvt);
        Assert.Equal(AgyStreamEventKind.Log, unknownSessionEvt!.Kind);
        Assert.Equal("conv-started-9", unknownSessionEvt.SessionId);

        var agyResultErrEvt = AgyStreamJsonParser.ParseLine("""{"event":"result","result":{"conversation_id":"abc","status":"ERROR","response":"","error":"stream input error"}}""");
        Assert.NotNull(agyResultErrEvt);
        Assert.Equal(AgyStreamEventKind.TurnResult, agyResultErrEvt!.Kind);
        Assert.True(agyResultErrEvt.IsError);
        Assert.Equal("stream input error", agyResultErrEvt.ErrorMessage);

        var toolEvt = AgyStreamJsonParser.ParseLine("""{"type":"tool_use","name":"edit_file","status":"running"}""");
        Assert.NotNull(toolEvt);
        Assert.Equal(AgyStreamEventKind.ProgressLog, toolEvt!.Kind);
        Assert.Contains("edit_file", toolEvt.Text, StringComparison.Ordinal);

        var deltaEvt = AgyStreamJsonParser.ParseLine("""{"type":"content_block_delta","delta":{"text":"Working on it..."}}""");
        Assert.NotNull(deltaEvt);
        Assert.Equal(AgyStreamEventKind.AssistantText, deltaEvt!.Kind);
        Assert.Equal("Working on it...", deltaEvt.Text);

        var assistantArrayEvt = AgyStreamJsonParser.ParseLine("""{"type":"assistant","message":{"content":[{"type":"text","text":"Hello "},{"type":"text","text":"world"}]}}""");
        Assert.NotNull(assistantArrayEvt);
        Assert.Equal(AgyStreamEventKind.AssistantText, assistantArrayEvt!.Kind);
        Assert.Equal("Hello world", assistantArrayEvt.Text);

        var resultEvt = AgyStreamJsonParser.ParseLine("""{"type":"result","result":"All done!","is_error":false}""");
        Assert.NotNull(resultEvt);
        Assert.Equal(AgyStreamEventKind.TurnResult, resultEvt!.Kind);
        Assert.False(resultEvt.IsError);
        Assert.Equal("All done!", resultEvt.Text);

        var errResultEvt = AgyStreamJsonParser.ParseLine("""{"type":"result","is_error":true,"error":"429 RESOURCE_EXHAUSTED"}""");
        Assert.NotNull(errResultEvt);
        Assert.Equal(AgyStreamEventKind.TurnResult, errResultEvt!.Kind);
        Assert.True(errResultEvt.IsError);
        Assert.Contains("429", errResultEvt.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorClassifier_TryParseRetryAfter_ParsesRelativeAndIsoTimestamps()
    {
        var now = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

        var relSeconds = AgyAuthErrorClassifier.TryParseRetryAfter("HTTP 429 Too Many Requests; retry-after: 180", now);
        Assert.Equal(now.AddSeconds(180), relSeconds);

        var relMinutes = AgyAuthErrorClassifier.TryParseRetryAfter("Quota exceeded, try again in 20 minutes", now);
        Assert.Equal(now.AddMinutes(20), relMinutes);

        var iso = AgyAuthErrorClassifier.TryParseRetryAfter("429 RESOURCE_EXHAUSTED. Quota resets at 2026-12-28T11:30:00Z", now);
        Assert.Equal(new DateTimeOffset(2026, 12, 28, 11, 30, 0, TimeSpan.Zero), iso);

        var capped = AgyAuthErrorClassifier.TryParseRetryAfter("Quota resets at 2030-01-01T00:00:00Z", now);
        Assert.Equal(now.AddHours(24), capped);

        // Regression checks for critic findings: past ISO, milliseconds, huge int overflow, non-HTTP 401/403/429 false positives.
        var pastIso = AgyAuthErrorClassifier.TryParseRetryAfter("Quota resets at 2020-01-01T00:00:00Z", now);
        Assert.Null(pastIso);

        var millis = AgyAuthErrorClassifier.TryParseRetryAfter("retry-after: 500ms", now);
        Assert.Equal(now.AddSeconds(1), millis);

        var hugeHours = AgyAuthErrorClassifier.TryParseRetryAfter("try again in 999999999 hours", now);
        Assert.Equal(now.AddHours(24), hugeHours);

        Assert.Equal(AgyErrorKind.Unknown, AgyAuthErrorClassifier.Classify("Connection failed on port 4012 (trace_id=403999)"));
        Assert.Equal(AgyErrorKind.Unknown, AgyAuthErrorClassifier.Classify("Processed 429 items in batch"));
    }

    [Fact]
    public void BuildArguments_IncludesMandatoryFlagsAndValidatedOptionalFlags()
    {
        var args = AgyAgentHarness.BuildArguments(new Dictionary<string, string>
        {
            ["agy.model"] = "gemini-2.5-pro",
            ["agy.effort"] = "HIGH",
            ["agy.mode"] = "auto"
        }, resumeSessionId: "conv-123_abc:1");

        Assert.DoesNotContain("--print", args);
        Assert.Contains("--output-format", args);
        Assert.Contains("--input-format", args);
        Assert.Contains("stream-json", args);
        Assert.Contains("--dangerously-skip-permissions", args);
        Assert.Contains("--no-server", args);
        Assert.Contains("--resume", args);
        Assert.Contains("conv-123_abc:1", args);
        Assert.Contains("--model", args);
        Assert.Contains("gemini-2.5-pro", args);
        Assert.Contains("--effort", args);
        Assert.Contains("high", args);
        Assert.Contains("--mode", args);
        Assert.Contains("auto", args);

        var invalidArgs = AgyAgentHarness.BuildArguments(new Dictionary<string, string>
        {
            ["agy.model"] = "--injected-flag",
            ["agy.effort"] = "invalid",
            ["agy.mode"] = "evil"
        }, resumeSessionId: "--injected-resume");

        Assert.DoesNotContain("--resume", invalidArgs);
        Assert.DoesNotContain("--model", invalidArgs);
        Assert.DoesNotContain("--effort", invalidArgs);
        Assert.DoesNotContain("--mode", invalidArgs);
    }

    [Fact]
    public async Task RunAsync_StreamsProgress_HandlesLiveFollowUp_AndWritesWorkspaceFile()
    {
        var fakeAgy = CreateFakeAgyExecutable("ok");
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-ok")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_tempRoot, "home-ok")).FullName;

        var userMessages = Channel.CreateUnbounded<UserMessageCommand>();
        var events = new RecordingEventSink();

        // Queue a follow-up user message before the first turn finishes to verify multi-turn stream-json stdin forwarding.
        await userMessages.Writer.WriteAsync(new UserMessageCommand(
            CommandId: Guid.NewGuid(),
            RunId: Guid.NewGuid(),
            MessageId: Guid.NewGuid(),
            Content: "Second turn follow-up",
            SentAt: DateTimeOffset.UtcNow));

        var harness = new AgyAgentHarness(
            new AlwaysAuthenticatedAdapter(),
            NullLogger<AgyAgentHarness>.Instance,
            new AgyHarnessOptions { Executable = fakeAgy });

        var result = await harness.RunAsync(CreateContext(workspace, home, "First turn prompt", userMessages.Reader, events));

        Assert.Equal(RunOutcome.Completed, result.Outcome);
        Assert.Contains("Turn 2 complete", result.Summary, StringComparison.Ordinal);
        Assert.Contains(events.Logs, l => l.Text.Contains("[tool] write_file", StringComparison.Ordinal));
        Assert.True(events.AgentMessages.Count(m => m.IsFinal) >= 2);
        Assert.Equal(["conv-test-1"], events.ReportedSessionIds);
        Assert.True(File.Exists(Path.Combine(workspace, "agy-turns.txt")));
        var lines = File.ReadAllLines(Path.Combine(workspace, "agy-turns.txt"));
        Assert.Equal(2, lines.Length);
    }

    [Fact]
    public async Task RunAsync_WhenResumeSessionIdProvided_PassesResumeFlagAndSkipsDuplicateReport()
    {
        var fakeAgy = CreateFakeAgyExecutable("resume-echo");
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-resume")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_tempRoot, "home-resume")).FullName;

        var userMessages = Channel.CreateUnbounded<UserMessageCommand>();
        var events = new RecordingEventSink();

        var harness = new AgyAgentHarness(
            new AlwaysAuthenticatedAdapter(),
            NullLogger<AgyAgentHarness>.Instance,
            new AgyHarnessOptions { Executable = fakeAgy });

        var result = await harness.RunAsync(
            CreateContext(workspace, home, "Continue work", userMessages.Reader, events, resumeSessionId: "conv-existing-99"));

        Assert.Equal(RunOutcome.Completed, result.Outcome);
        Assert.Empty(events.ReportedSessionIds);
        var recordedArgs = File.ReadAllText(Path.Combine(workspace, "agy-args.txt"));
        Assert.Contains("--resume", recordedArgs, StringComparison.Ordinal);
        Assert.Contains("conv-existing-99", recordedArgs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_WhenSessionIdChangesFromResumedValue_ReportsNewSessionId()
    {
        var fakeAgy = CreateFakeAgyExecutable("resume-echo");
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-resume-change")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_tempRoot, "home-resume-change")).FullName;

        var userMessages = Channel.CreateUnbounded<UserMessageCommand>();
        var events = new RecordingEventSink();

        var harness = new AgyAgentHarness(
            new AlwaysAuthenticatedAdapter(),
            NullLogger<AgyAgentHarness>.Instance,
            new AgyHarnessOptions { Executable = fakeAgy });

        var result = await harness.RunAsync(
            CreateContext(workspace, home, "Continue work", userMessages.Reader, events, resumeSessionId: "conv-old-1"));

        Assert.Equal(RunOutcome.Completed, result.Outcome);
        Assert.Equal(["conv-existing-99"], events.ReportedSessionIds);
    }

    [Fact]
    public async Task RunAsync_WhenQuotaExceeded429_ReturnsQuotaExceededWithRetryAfter()
    {
        var fakeAgy = CreateFakeAgyExecutable("quota429");
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-429")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_tempRoot, "home-429")).FullName;

        var userMessages = Channel.CreateUnbounded<UserMessageCommand>();
        var events = new RecordingEventSink();

        var harness = new AgyAgentHarness(
            new AlwaysAuthenticatedAdapter(),
            NullLogger<AgyAgentHarness>.Instance,
            new AgyHarnessOptions { Executable = fakeAgy });

        var before = DateTimeOffset.UtcNow;
        var result = await harness.RunAsync(CreateContext(workspace, home, "Hit quota", userMessages.Reader, events));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal(ProtocolErrorCodes.QuotaExceeded, result.ErrorCode);
        Assert.NotNull(result.RetryAfter);
        Assert.True(result.RetryAfter!.Value >= before.AddSeconds(290));
    }

    [Fact]
    public async Task RunAsync_WhenAuthFails401_ReturnsNeedsReauth()
    {
        var fakeAgy = CreateFakeAgyExecutable("auth401");
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-401")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_tempRoot, "home-401")).FullName;

        var userMessages = Channel.CreateUnbounded<UserMessageCommand>();
        var events = new RecordingEventSink();

        var harness = new AgyAgentHarness(
            new AlwaysAuthenticatedAdapter(),
            NullLogger<AgyAgentHarness>.Instance,
            new AgyHarnessOptions { Executable = fakeAgy });

        var result = await harness.RunAsync(CreateContext(workspace, home, "Hit 401", userMessages.Reader, events));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal(ProtocolErrorCodes.NeedsReauth, result.ErrorCode);
    }

    [Fact]
    public async Task RunAsync_WhenCancelled_KillsChildProcessAndThrowsOperationCanceled()
    {
        var fakeAgy = CreateFakeAgyExecutable("hang");
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-cancel")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_tempRoot, "home-cancel")).FullName;

        var userMessages = Channel.CreateUnbounded<UserMessageCommand>();
        var events = new RecordingEventSink();

        var harness = new AgyAgentHarness(
            new AlwaysAuthenticatedAdapter(),
            NullLogger<AgyAgentHarness>.Instance,
            new AgyHarnessOptions { Executable = fakeAgy });

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.RunAsync(CreateContext(workspace, home, "Hang forever", userMessages.Reader, events), cts.Token));
    }

    private static HarnessExecutionContext CreateContext(
        string workspace,
        string home,
        string prompt,
        ChannelReader<UserMessageCommand> userMessages,
        IHarnessEventSink events,
        string? resumeSessionId = null) =>
        new(
            Command: new StartTaskCommand(
                CommandId: Guid.NewGuid(),
                RunId: Guid.NewGuid(),
                TaskId: Guid.NewGuid(),
                RepositoryUrl: "https://example.invalid/repo.git",
                BranchName: "ershov/test",
                Prompt: prompt,
                HarnessType: HarnessType.Agy,
                IssuedAt: DateTimeOffset.UtcNow,
                ResumeSessionId: resumeSessionId),
            WorkspaceDirectory: workspace,
            ProxyEnvironment: new Dictionary<string, string>(),
            UserMessages: userMessages,
            AuthHandler: new NoOpAuthHandler(),
            Events: events,
            HomeDirectory: home);

    private string CreateFakeAgyExecutable(string mode)
    {
        Directory.CreateDirectory(_tempRoot);

        if (OperatingSystem.IsWindows())
        {
            var scriptPath = Path.Combine(_tempRoot, $"fake-agy-{mode}.cmd");
            var psBody = mode switch
            {
                "ok" => """
                    $turn = 0
                    while (($line = [Console]::In.ReadLine()) -ne $null) {
                      if ([string]::IsNullOrWhiteSpace($line)) { continue }
                      $turn++
                      Add-Content -Path (Join-Path (Get-Location) 'agy-turns.txt') -Value "turn-$turn"
                      [Console]::Out.WriteLine('{"type":"tool_use","name":"write_file","status":"ok"}')
                      [Console]::Out.WriteLine(('{"type":"content_block_delta","delta":{"text":"Processed turn ' + $turn + '"}}'))
                      [Console]::Out.WriteLine(('{"event":"result","result":{"conversation_id":"conv-test-1","status":"SUCCESS","response":"Turn ' + $turn + ' complete"}}'))
                      [Console]::Out.Flush()
                    }
                    exit 0
                    """,
                "resume-echo" => """
                    Set-Content -Path (Join-Path (Get-Location) 'agy-args.txt') -Value ($args -join ' ')
                    $null = [Console]::In.ReadLine()
                    [Console]::Out.WriteLine('{"event":"result","result":{"conversation_id":"conv-existing-99","status":"SUCCESS","response":"Resumed OK"}}')
                    [Console]::Out.Flush()
                    exit 0
                    """,
                "quota429" => """
                    $null = [Console]::In.ReadLine()
                    [Console]::Out.WriteLine('{"type":"error","error":"HTTP 429 RESOURCE_EXHAUSTED: retry-after: 300"}')
                    [Console]::Out.Flush()
                    exit 1
                    """,
                "auth401" => """
                    $null = [Console]::In.ReadLine()
                    [Console]::Error.WriteLine('Error 401 Unauthorized: invalid_grant')
                    exit 1
                    """,
                "hang" => """
                    $null = [Console]::In.ReadLine()
                    [Console]::Out.WriteLine('{"type":"status","message":"running"}')
                    [Console]::Out.Flush()
                    Start-Sleep -Seconds 30
                    exit 0
                    """,
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };

            var psFile = Path.Combine(_tempRoot, $"fake-agy-{mode}.ps1");
            File.WriteAllText(psFile, psBody);
            File.WriteAllText(scriptPath, $"@echo off\r\npowershell -NoProfile -ExecutionPolicy Bypass -File \"{psFile}\" %*\r\nexit /b %ERRORLEVEL%\r\n");
            return scriptPath;
        }
        else
        {
            var scriptPath = Path.Combine(_tempRoot, $"fake-agy-{mode}.sh");
            var sh = mode switch
            {
                "ok" => """
                    #!/usr/bin/env sh
                    turn=0
                    while IFS= read -r line; do
                      [ -z "$line" ] && continue
                      turn=$((turn + 1))
                      echo "turn-$turn" >> "./agy-turns.txt"
                      printf '{"type":"tool_use","name":"write_file","status":"ok"}\n'
                      printf '{"type":"content_block_delta","delta":{"text":"Processed turn %s"}}\n' "$turn"
                      printf '{"event":"result","result":{"conversation_id":"conv-test-1","status":"SUCCESS","response":"Turn %s complete"}}\n' "$turn"
                    done
                    exit 0
                    """,
                "resume-echo" => """
                    #!/usr/bin/env sh
                    printf '%s' "$*" > "./agy-args.txt"
                    IFS= read -r _
                    printf '{"event":"result","result":{"conversation_id":"conv-existing-99","status":"SUCCESS","response":"Resumed OK"}}\n'
                    exit 0
                    """,
                "quota429" => """
                    #!/usr/bin/env sh
                    IFS= read -r _
                    printf '{"type":"error","error":"HTTP 429 RESOURCE_EXHAUSTED: retry-after: 300"}\n'
                    exit 1
                    """,
                "auth401" => """
                    #!/usr/bin/env sh
                    IFS= read -r _
                    echo "Error 401 Unauthorized: invalid_grant" >&2
                    exit 1
                    """,
                "hang" => """
                    #!/usr/bin/env sh
                    IFS= read -r _
                    printf '{"type":"status","message":"running"}\n'
                    sleep 30
                    exit 0
                    """,
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };

            File.WriteAllText(scriptPath, sh.Replace("\r\n", "\n"));
            File.SetUnixFileMode(
                scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return scriptPath;
        }
    }

    private sealed class AlwaysAuthenticatedAdapter : IAgyAuthAdapter
    {
        public Task<AgyAuthResult> EnsureAuthenticatedAsync(AgyAuthContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(AgyAuthResult.Ok(reusedExistingSession: true));
    }

    private sealed class NoOpAuthHandler : IInteractiveAuthHandler
    {
        public Task<string> RequestAuthCodeAsync(AuthPromptRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Auth should not be requested.");
    }

    private sealed class RecordingEventSink : IHarnessEventSink
    {
        public List<(RunLogLevel Level, string Text)> Logs { get; } = [];
        public List<(Guid MessageId, string Content, bool IsFinal)> AgentMessages { get; } = [];
        public List<string> ReportedSessionIds { get; } = [];

        public Task LogAsync(RunLogLevel level, string text, CancellationToken cancellationToken = default)
        {
            Logs.Add((level, text));
            return Task.CompletedTask;
        }

        public Task SendAgentMessageAsync(Guid messageId, string content, bool isFinal = false, CancellationToken cancellationToken = default)
        {
            AgentMessages.Add((messageId, content, isFinal));
            return Task.CompletedTask;
        }

        public Task ReportSessionIdAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            ReportedSessionIds.Add(sessionId);
            return Task.CompletedTask;
        }
    }
}
