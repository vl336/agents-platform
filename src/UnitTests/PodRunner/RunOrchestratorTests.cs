using System.Net;
using System.Threading.Channels;
using PodRunner.Client;
using PodRunner.Harness;
using PodRunner.Security;
using PodRunner.Services;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class RunOrchestratorTests : IDisposable
{
    private readonly string _tempWorkspace = Path.Combine(
        Path.GetTempPath(),
        $"run-orchestrator-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempWorkspace))
        {
            Directory.Delete(_tempWorkspace, recursive: true);
        }
    }

    private static StartTaskCommand CreateStartCommand(
        HarnessType harnessType = HarnessType.Mock,
        IReadOnlyDictionary<string, string>? options = null) =>
        new(
            CommandId: Guid.NewGuid(),
            RunId: Guid.NewGuid(),
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "https://example.invalid/repo.git",
            BranchName: "main",
            Prompt: "Do work",
            HarnessType: harnessType,
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "1.2.3.4",
            ExpectedExitCidr: null,
            Options: options);

    private RunOrchestrator CreateOrchestrator(
        StubChannelClient client,
        IEgressGuard? egressGuard = null,
        IGitWorkspacePreparer? workspacePreparer = null,
        IAgentHarness? harness = null) =>
        new(
            channelClient: client,
            egressGuard: egressGuard ?? new StubEgressGuard(GuardOk()),
            proxyUri: new Uri("http://proxy:1080"),
            controlPlaneUrl: new Uri("http://control-plane:8080"),
            workspacePreparer: workspacePreparer,
            harnessFactory: harness is null ? new HarnessRegistry([]) : new HarnessRegistry([harness]),
            workspaceDirectory: _tempWorkspace);

    private static EgressGuardResult GuardOk(IReadOnlyDictionary<string, string>? env = null) =>
        new(true, false, IPAddress.Parse("1.2.3.4"), env ?? new Dictionary<string, string>());

    private static EgressGuardResult GuardFail(string errorCode, string errorMessage) =>
        new(false, false, null, new Dictionary<string, string>(), errorCode, errorMessage);

    private static HarnessResult CompletedResult(string summary) =>
        new(RunOutcome.Completed, Summary: summary);

    private static HarnessResult CancelledResult(string summary) =>
        new(RunOutcome.Cancelled, Summary: summary);

    [Fact]
    public async Task ExecuteRunAsync_HappyPathWithGit_TransitionsPerAdr002AndCompletes()
    {
        var client = new StubChannelClient();
        var preparer = new StubWorkspacePreparer(WorkspacePrepareResult.Ok(wasCloned: true));
        var harness = new StubHarness((_, _) => Task.FromResult(CompletedResult("done")));
        var orchestrator = CreateOrchestrator(client, workspacePreparer: preparer, harness: harness);

        var outcome = await orchestrator.ExecuteRunAsync(CreateStartCommand());

        Assert.Equal(RunOutcome.Completed, outcome);
        Assert.Equal(
            [RunStatus.VerifyingProxy, RunStatus.PreparingWorkspace, RunStatus.Running],
            client.StatusTransitions);
        var completion = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.Completed, completion.Outcome);
        Assert.Equal("done", completion.Summary);
        Assert.Equal(1, preparer.Calls);
        Assert.Equal(1, harness.Calls);
    }

    [Fact]
    public async Task ExecuteRunAsync_SkipGit_CreatesWorkspaceWithoutCallingPreparer()
    {
        var client = new StubChannelClient();
        var preparer = new StubWorkspacePreparer(WorkspacePrepareResult.Ok(wasCloned: true));
        var harness = new StubHarness((_, _) => Task.FromResult(CompletedResult("ok")));
        var orchestrator = CreateOrchestrator(client, workspacePreparer: preparer, harness: harness);

        var command = CreateStartCommand(options: new Dictionary<string, string> { ["workspace.skipGit"] = "true" });
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var outcome = await orchestrator.ExecuteRunAsync(command, testCts.Token);

        Assert.Equal(RunOutcome.Completed, outcome);
        Assert.True(Directory.Exists(_tempWorkspace));
        Assert.Equal(0, preparer.Calls);
        Assert.Equal([RunStatus.VerifyingProxy, RunStatus.PreparingWorkspace, RunStatus.Running], client.StatusTransitions);
    }

    [Fact]
    public async Task ExecuteRunAsync_EgressGuardFails_ReportsProxyCheckFailedAndStops()
    {
        var client = new StubChannelClient();
        var preparer = new StubWorkspacePreparer(WorkspacePrepareResult.Ok(wasCloned: true));
        var harness = new StubHarness((_, _) => Task.FromResult(CompletedResult("ok")));
        var guard = new StubEgressGuard(GuardFail("IP_MISMATCH", "Exit IP mismatch"));
        var orchestrator = CreateOrchestrator(client, egressGuard: guard, workspacePreparer: preparer, harness: harness);

        var outcome = await orchestrator.ExecuteRunAsync(CreateStartCommand());

        Assert.Equal(RunOutcome.ProxyCheckFailed, outcome);
        Assert.Equal([RunStatus.VerifyingProxy], client.StatusTransitions);
        Assert.Equal(0, preparer.Calls);
        Assert.Equal(0, harness.Calls);

        var completion = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.ProxyCheckFailed, completion.Outcome);
        Assert.Equal("IP_MISMATCH", completion.ErrorCode);
        Assert.Equal("Exit IP mismatch", completion.ErrorMessage);
        Assert.Contains(client.Logs, l => l.Source == RunLogSource.EgressGuard && l.Level == RunLogLevel.Error && l.Text.Contains("Egress Guard blocked run (IP_MISMATCH)"));
    }

    [Fact]
    public async Task ExecuteRunAsync_UnsupportedHarness_ReportsFailedWithoutPreparingWorkspace()
    {
        var client = new StubChannelClient();
        var preparer = new StubWorkspacePreparer(WorkspacePrepareResult.Ok(wasCloned: true));
        var orchestrator = CreateOrchestrator(client, workspacePreparer: preparer, harness: null);

        var outcome = await orchestrator.ExecuteRunAsync(CreateStartCommand(HarnessType.Agy));

        Assert.Equal(RunOutcome.Failed, outcome);
        Assert.Equal(0, preparer.Calls);
        var completion = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.Failed, completion.Outcome);
        Assert.Equal("UNSUPPORTED_HARNESS", completion.ErrorCode);
    }

    [Fact]
    public async Task ExecuteRunAsync_WorkspacePrepareFails_ReportsFailedWithoutStartingHarness()
    {
        var client = new StubChannelClient();
        var preparer = new StubWorkspacePreparer(WorkspacePrepareResult.Fail("GIT_CLONE_FAILED", "clone error"));
        var harness = new StubHarness((_, _) => Task.FromResult(CompletedResult("ok")));
        var orchestrator = CreateOrchestrator(client, workspacePreparer: preparer, harness: harness);

        var outcome = await orchestrator.ExecuteRunAsync(CreateStartCommand());

        Assert.Equal(RunOutcome.Failed, outcome);
        Assert.Equal(0, harness.Calls);
        var completion = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.Failed, completion.Outcome);
        Assert.Equal("GIT_CLONE_FAILED", completion.ErrorCode);
        Assert.Equal("clone error", completion.ErrorMessage);
        Assert.Contains(client.Logs, l => l.Source == RunLogSource.Git && l.Level == RunLogLevel.Error && l.Text.Contains("GIT_CLONE_FAILED"));
    }

    [Fact]
    public async Task ExecuteRunAsync_HarnessReturnsCancelled_TransitionsThroughCancelling()
    {
        var client = new StubChannelClient();
        var harness = new StubHarness((_, _) => Task.FromResult(CancelledResult("stopped by harness")));
        var orchestrator = CreateOrchestrator(client, harness: harness);

        var command = CreateStartCommand(options: new Dictionary<string, string> { ["workspace.skipGit"] = "true" });
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var outcome = await orchestrator.ExecuteRunAsync(command, testCts.Token);

        Assert.Equal(RunOutcome.Cancelled, outcome);
        Assert.Equal(
            [RunStatus.VerifyingProxy, RunStatus.PreparingWorkspace, RunStatus.Running, RunStatus.Cancelling],
            client.StatusTransitions);
        var completion = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.Cancelled, completion.Outcome);
    }

    [Fact]
    public async Task ExecuteRunAsync_CancelCommandDuringHarness_CancelsAndReportsOnce()
    {
        var client = new StubChannelClient();
        var command = CreateStartCommand(options: new Dictionary<string, string> { ["workspace.skipGit"] = "true" });
        var harness = new StubHarness(async (_, ct) =>
        {
            client.CommandWriter.TryWrite(new CancelTaskCommand(
                Guid.NewGuid(),
                command.RunId,
                "user cancelled",
                DateTimeOffset.UtcNow));
            await Task.Delay(Timeout.Infinite, ct);
            return CompletedResult("unreachable");
        });
        var orchestrator = CreateOrchestrator(client, harness: harness);

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var outcome = await orchestrator.ExecuteRunAsync(command, testCts.Token);

        Assert.Equal(RunOutcome.Cancelled, outcome);
        Assert.Contains(RunStatus.Cancelling, client.StatusTransitions);
        var completion = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.Cancelled, completion.Outcome);
        Assert.Equal("user cancelled", completion.Summary);
    }

    [Fact]
    public async Task ExecuteRunAsync_TimeoutException_ReportsTimedOutOnce()
    {
        var client = new StubChannelClient();
        var harness = new StubHarness((_, _) => throw new TimeoutException("timed out"));
        var orchestrator = CreateOrchestrator(client, harness: harness);

        var command = CreateStartCommand(options: new Dictionary<string, string> { ["workspace.skipGit"] = "true" });
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var outcome = await orchestrator.ExecuteRunAsync(command, testCts.Token);

        Assert.Equal(RunOutcome.TimedOut, outcome);
        var completion = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.TimedOut, completion.Outcome);
        Assert.Equal("RUN_TIMEOUT", completion.ErrorCode);
    }

    [Fact]
    public async Task ExecuteRunAsync_UnhandledException_ReportsFailedOnce()
    {
        var client = new StubChannelClient();
        var harness = new StubHarness((_, _) => throw new InvalidOperationException("boom"));
        var orchestrator = CreateOrchestrator(client, harness: harness);

        var command = CreateStartCommand(options: new Dictionary<string, string> { ["workspace.skipGit"] = "true" });
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var outcome = await orchestrator.ExecuteRunAsync(command, testCts.Token);

        Assert.Equal(RunOutcome.Failed, outcome);
        var completion = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.Failed, completion.Outcome);
        Assert.Equal("HARNESS_EXCEPTION", completion.ErrorCode);
        Assert.Equal("boom", completion.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteRunAsync_WhenAlreadyTerminal_DoesNotSendDuplicateCompletion()
    {
        var client = new StubChannelClient();
        var harness = new StubHarness((_, _) =>
        {
            client.CurrentStatus = RunStatus.Failed;
            throw new InvalidOperationException("boom");
        });
        var orchestrator = CreateOrchestrator(client, harness: harness);

        var command = CreateStartCommand(options: new Dictionary<string, string> { ["workspace.skipGit"] = "true" });
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var outcome = await orchestrator.ExecuteRunAsync(command, testCts.Token);

        Assert.Equal(RunOutcome.Failed, outcome);
        Assert.Empty(client.Completions);
    }

    [Fact]
    public async Task ExecuteWithEgressGuardAsync_WhenGuardSucceeds_InvokesCallbackWithProxyEnv()
    {
        var expectedEnv = new Dictionary<string, string> { ["HTTP_PROXY"] = "http://proxy:1080" };
        var client = new StubChannelClient();
        var guard = new StubEgressGuard(GuardOk(expectedEnv));
        var orchestrator = CreateOrchestrator(client, egressGuard: guard);

        IReadOnlyDictionary<string, string>? observedEnv = null;
        var outcome = await orchestrator.ExecuteWithEgressGuardAsync(
            CreateStartCommand(),
            (_, env, _) =>
            {
                observedEnv = env;
                return Task.FromResult(RunOutcome.Completed);
            });

        Assert.Equal(RunOutcome.Completed, outcome);
        Assert.Same(expectedEnv, observedEnv);
        Assert.Empty(client.Completions);
    }

    [Fact]
    public async Task ExecuteRunAsync_WhenProxyCheckCompletionThrows_DoesNotSendDuplicateCompletion()
    {
        var client = new StubChannelClient
        {
            ThrowOnComplete = new OperationCanceledException("report timed out")
        };
        var guard = new StubEgressGuard(GuardFail("IP_MISMATCH", "Exit IP mismatch"));
        var orchestrator = CreateOrchestrator(client, egressGuard: guard);

        var outcome = await orchestrator.ExecuteRunAsync(CreateStartCommand());

        Assert.Equal(RunOutcome.Failed, outcome);
        Assert.Equal(1, client.CompleteAttempts);
    }

    [Fact]
    public async Task ExecuteRunAsync_WhenChannelCancellationRequestedDuringVerifyProxy_ReportsCancelledOnce()
    {
        using var cancelCts = new CancellationTokenSource();
        var client = new StubChannelClient
        {
            CancellationRequestedToken = cancelCts.Token,
            CancellationReason = "cancelled during proxy check"
        };
        var guard = new StubEgressGuard((_, ct) =>
        {
            cancelCts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(GuardOk());
        });
        var orchestrator = CreateOrchestrator(client, egressGuard: guard);

        var outcome = await orchestrator.ExecuteRunAsync(CreateStartCommand());

        Assert.Equal(RunOutcome.Cancelled, outcome);
        Assert.Contains(RunStatus.Cancelling, client.StatusTransitions);
        var completion = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.Cancelled, completion.Outcome);
        Assert.Equal("cancelled during proxy check", completion.Summary);
    }

    [Fact]
    public async Task ExecuteRunAsync_WhenCallerTokenCancelled_PropagatesOperationCanceledWithoutReportingFailure()
    {
        using var callerCts = new CancellationTokenSource();
        var client = new StubChannelClient();
        var harness = new StubHarness(async (_, ct) =>
        {
            callerCts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return CompletedResult("unreachable");
        });
        var orchestrator = CreateOrchestrator(client, harness: harness);

        var command = CreateStartCommand(options: new Dictionary<string, string> { ["workspace.skipGit"] = "true" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => orchestrator.ExecuteRunAsync(command, callerCts.Token));

        Assert.Empty(client.Completions);
    }

    private sealed record LogEntry(RunLogLevel Level, RunLogSource Source, string Text);
    private sealed record CompletionEntry(RunOutcome Outcome, string? Summary, string? ErrorCode, string? ErrorMessage);

    private sealed class StubChannelClient : IRunnerChannelClient
    {
        private readonly Channel<IControlPlaneCommand> _commands = Channel.CreateUnbounded<IControlPlaneCommand>();
        public ChannelWriter<IControlPlaneCommand> CommandWriter => _commands.Writer;
        public List<RunStatus> StatusTransitions { get; } = [];
        public List<LogEntry> Logs { get; } = [];
        public List<CompletionEntry> Completions { get; } = [];
        public int CompleteAttempts { get; private set; }
        public Exception? ThrowOnComplete { get; init; }

        public ChannelReader<IControlPlaneCommand> Commands => _commands.Reader;
        public CancellationToken CancellationRequestedToken { get; init; } = CancellationToken.None;
        public string? CancellationReason { get; init; }
        public RunStatus CurrentStatus { get; set; } = RunStatus.Starting;
        public bool IsConnected => true;

        public Task ConnectAndReportReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendStatusChangedAsync(RunStatus newStatus, string? message = null, CancellationToken cancellationToken = default)
        {
            CurrentStatus = newStatus;
            StatusTransitions.Add(newStatus);
            return Task.CompletedTask;
        }

        public Task SendLogAsync(RunLogLevel level, RunLogSource source, string text, CancellationToken cancellationToken = default)
        {
            Logs.Add(new LogEntry(level, source, text));
            return Task.CompletedTask;
        }

        public Task SendAgentMessageAsync(Guid messageId, string content, bool isFinal = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RequestAuthAsync(Guid requestId, string authUrl, string? instructions = null, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendHarnessSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendCompletedAsync(
            RunOutcome outcome,
            string? summary = null,
            string? errorCode = null,
            string? errorMessage = null,
            DateTimeOffset? retryAfter = null,
            CancellationToken cancellationToken = default)
        {
            CompleteAttempts++;
            if (ThrowOnComplete is not null)
            {
                throw ThrowOnComplete;
            }

            CurrentStatus = outcome.ToRunStatus();
            Completions.Add(new CompletionEntry(outcome, summary, errorCode, errorMessage));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubEgressGuard(Func<StartTaskCommand, CancellationToken, Task<EgressGuardResult>> verify) : IEgressGuard
    {
        public StubEgressGuard(EgressGuardResult result)
            : this((_, _) => Task.FromResult(result))
        {
        }

        public Task<EgressGuardResult> VerifyAsync(
            Uri? proxyUri,
            Uri controlPlaneUrl,
            StartTaskCommand command,
            CancellationToken cancellationToken = default) =>
            verify(command, cancellationToken);
    }

    private sealed class StubWorkspacePreparer(WorkspacePrepareResult result) : IGitWorkspacePreparer
    {
        public int Calls { get; private set; }

        public Task<WorkspacePrepareResult> PrepareAsync(
            WorkspacePrepareRequest request,
            Func<RunLogLevel, string, CancellationToken, Task>? logAsync = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private sealed class StubHarness(Func<HarnessExecutionContext, CancellationToken, Task<HarnessResult>> run) : IAgentHarness
    {
        public HarnessType HarnessType => HarnessType.Mock;
        public int Calls { get; private set; }

        public Task<HarnessResult> RunAsync(HarnessExecutionContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return run(context, cancellationToken);
        }
    }
}
