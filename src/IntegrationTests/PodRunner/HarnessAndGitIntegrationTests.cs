using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Client;
using PodRunner.Harness;
using PodRunner.Security;
using PodRunner.Services;
using Shared.Protocol;

namespace IntegrationTests.PodRunner;

public sealed class HarnessAndGitIntegrationTests : IDisposable
{
    private readonly string _rootTempDir;

    public HarnessAndGitIntegrationTests()
    {
        _rootTempDir = Path.Combine(Path.GetTempPath(), $"podrunner-t23-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootTempDir);
    }

    public void Dispose()
    {
        TryDeleteDirectory(_rootTempDir);
    }

    [Fact]
    public async Task EndToEnd_NormalRun_CreatesWorkspaceDirectoryAndRunsHarnessThroughProxy()
    {
        var workspaceDir = Path.Combine(_rootTempDir, "pvc-workspace");

        await using var proxy = await FakeIpProxyServer.StartAsync("203.0.113.10");
        await using var controlPlane = await TestControlPlaneServer.StartAsync();

        var run1Id = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await using (var client1 = CreateChannelClient(controlPlane.BaseUri, run1Id))
        {
            await client1.ConnectAndReportReadyAsync(cts.Token);
            var orchestrator1 = CreateOrchestrator(client1, proxy.ProxyUri, controlPlane.BaseUri, workspaceDir);

            var start1 = new StartTaskCommand(
                CommandId: Guid.NewGuid(),
                RunId: run1Id,
                TaskId: Guid.NewGuid(),
                RepositoryUrl: "http://git-origin.invalid/repo.git",
                BranchName: "main",
                Prompt: "First run",
                HarnessType: HarnessType.Mock,
                IssuedAt: DateTimeOffset.UtcNow,
                ExpectedExitIp: "203.0.113.10",
                Options: new Dictionary<string, string>
                {
                    ["mock.steps"] = "2",
                    ["mock.stepDelayMs"] = "0"
                });

            var outcome1 = await orchestrator1.ExecuteRunAsync(start1, cts.Token);
            Assert.Equal(RunOutcome.Completed, outcome1);
        }

        Assert.True(Directory.Exists(workspaceDir));
        Assert.True(File.Exists(Path.Combine(workspaceDir, MockAgentHarness.DefaultTargetFile)));

        var statuses1 = controlPlane.Events
            .OfType<RunStatusChangedEvent>()
            .Where(e => e.RunId == run1Id)
            .Select(e => e.Status)
            .ToArray();
        Assert.Contains(RunStatus.VerifyingProxy, statuses1);
        Assert.Contains(RunStatus.PreparingWorkspace, statuses1);
        Assert.Contains(RunStatus.Running, statuses1);

        var mockLog = await File.ReadAllTextAsync(Path.Combine(workspaceDir, MockAgentHarness.DefaultTargetFile));
        Assert.Contains("First run", mockLog);
    }

    [Fact]
    public async Task EndToEnd_LiveChatDuringRun_ReceivesAndRespondsToUserMessages()
    {
        var workspaceDir = Path.Combine(_rootTempDir, "chat-workspace");
        var runId = Guid.NewGuid();

        await using var proxy = await FakeIpProxyServer.StartAsync("203.0.113.10");
        await using var controlPlane = await TestControlPlaneServer.StartAsync();
        await using var client = CreateChannelClient(controlPlane.BaseUri, runId);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAndReportReadyAsync(cts.Token);

        var orchestrator = CreateOrchestrator(client, proxy.ProxyUri, controlPlane.BaseUri, workspaceDir);
        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "http://git-origin.invalid/repo.git",
            BranchName: "main",
            Prompt: "Interactive chat run",
            HarnessType: HarnessType.Mock,
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10",
            Options: new Dictionary<string, string>
            {
                ["mock.steps"] = "1",
                ["mock.stepDelayMs"] = "0",
                ["mock.waitForUserMessages"] = "2"
            });

        var runTask = orchestrator.ExecuteRunAsync(startCmd, cts.Token);

        await controlPlane.WaitForStatusAsync(runId, RunStatus.Running, cts.Token);

        await controlPlane.SendUserMessageAsync(runId, "First follow-up instruction", cts.Token);
        await controlPlane.SendUserMessageAsync(runId, "Second follow-up instruction", cts.Token);

        var outcome = await runTask;
        Assert.Equal(RunOutcome.Completed, outcome);

        var agentMessages = controlPlane.Events.OfType<AgentMessageEvent>().Where(e => e.RunId == runId).ToArray();
        Assert.Contains(agentMessages, m => m.Content.Contains("First follow-up instruction"));
        Assert.Contains(agentMessages, m => m.Content.Contains("Second follow-up instruction"));
        Assert.Contains(agentMessages, m => m.IsFinal);

        var logFile = await File.ReadAllTextAsync(Path.Combine(workspaceDir, MockAgentHarness.DefaultTargetFile));
        Assert.Contains("First follow-up instruction", logFile);
        Assert.Contains("Second follow-up instruction", logFile);
    }

    [Fact]
    public async Task EndToEnd_CancelTaskCommand_TransitionsToCancellingAndCancelled()
    {
        var workspaceDir = Path.Combine(_rootTempDir, "cancel-workspace");
        var runId = Guid.NewGuid();

        await using var proxy = await FakeIpProxyServer.StartAsync("203.0.113.10");
        await using var controlPlane = await TestControlPlaneServer.StartAsync();
        await using var client = CreateChannelClient(controlPlane.BaseUri, runId);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAndReportReadyAsync(cts.Token);

        var orchestrator = CreateOrchestrator(client, proxy.ProxyUri, controlPlane.BaseUri, workspaceDir);
        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "http://git-origin.invalid/repo.git",
            BranchName: "main",
            Prompt: "Long running task",
            HarnessType: HarnessType.Mock,
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10",
            Options: new Dictionary<string, string>
            {
                ["mock.steps"] = "50",
                ["mock.stepDelayMs"] = "200"
            });

        var runTask = orchestrator.ExecuteRunAsync(startCmd, cts.Token);

        await controlPlane.WaitForStatusAsync(runId, RunStatus.Running, cts.Token);
        await controlPlane.SendCancelAsync(runId, "User clicked Stop", cts.Token);

        var outcome = await runTask;
        Assert.Equal(RunOutcome.Cancelled, outcome);

        var statuses = controlPlane.Events
            .OfType<RunStatusChangedEvent>()
            .Where(e => e.RunId == runId)
            .Select(e => e.Status)
            .ToArray();
        Assert.Contains(RunStatus.Cancelling, statuses);

        var completed = Assert.Single(controlPlane.Events.OfType<RunCompletedEvent>(), e => e.RunId == runId);
        Assert.Equal(RunOutcome.Cancelled, completed.Outcome);
        Assert.Equal("User clicked Stop", completed.Summary);
    }

    [Fact]
    public async Task EndToEnd_InteractiveAuthScenario_WaitsForAuthCodeResumesAndNeverLogsCode()
    {
        const string secretAuthCode = "MOCK-SECRET-CODE-987654";
        var workspaceDir = Path.Combine(_rootTempDir, "auth-workspace");
        var runId = Guid.NewGuid();

        await using var proxy = await FakeIpProxyServer.StartAsync("203.0.113.10");
        await using var controlPlane = await TestControlPlaneServer.StartAsync();
        await using var client = CreateChannelClient(controlPlane.BaseUri, runId);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAndReportReadyAsync(cts.Token);

        var orchestrator = CreateOrchestrator(client, proxy.ProxyUri, controlPlane.BaseUri, workspaceDir);
        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "http://git-origin.invalid/repo.git",
            BranchName: "main",
            Prompt: "Auth required task",
            HarnessType: HarnessType.Mock,
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10",
            Options: new Dictionary<string, string>
            {
                ["mock.steps"] = "2",
                ["mock.stepDelayMs"] = "0",
                ["mock.requireAuth"] = "true",
                ["mock.expectedAuthCode"] = secretAuthCode
            });

        var runTask = orchestrator.ExecuteRunAsync(startCmd, cts.Token);

        var authEvent = await controlPlane.WaitForAuthRequestAsync(runId, cts.Token);
        Assert.Equal(MockAgentHarness.DefaultAuthUrl, authEvent.AuthUrl);

        await controlPlane.SendAuthCodeAsync(runId, authEvent.RequestId, secretAuthCode, cts.Token);

        var outcome = await runTask;
        Assert.Equal(RunOutcome.Completed, outcome);

        var statuses = controlPlane.Events
            .OfType<RunStatusChangedEvent>()
            .Where(e => e.RunId == runId)
            .Select(e => e.Status)
            .ToArray();
        Assert.Contains(RunStatus.WaitingForAuth, statuses);
        Assert.True(
            Array.LastIndexOf(statuses, RunStatus.Running) > Array.IndexOf(statuses, RunStatus.WaitingForAuth),
            "Expected status to return to Running after WaitingForAuth.");

        Assert.DoesNotContain(
            controlPlane.Events.OfType<RunLogEvent>(),
            l => l.Text.Contains(secretAuthCode, StringComparison.Ordinal));
        Assert.DoesNotContain(
            controlPlane.Events.OfType<AgentMessageEvent>(),
            m => m.Content.Contains(secretAuthCode, StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndToEnd_InteractiveAuthTimeout_ReportsTimedOut()
    {
        var workspaceDir = Path.Combine(_rootTempDir, "auth-timeout-workspace");
        var runId = Guid.NewGuid();

        await using var proxy = await FakeIpProxyServer.StartAsync("203.0.113.10");
        await using var controlPlane = await TestControlPlaneServer.StartAsync();
        await using var client = CreateChannelClient(controlPlane.BaseUri, runId);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAndReportReadyAsync(cts.Token);

        var orchestrator = CreateOrchestrator(client, proxy.ProxyUri, controlPlane.BaseUri, workspaceDir);
        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "http://git-origin.invalid/repo.git",
            BranchName: "main",
            Prompt: "Auth timeout task",
            HarnessType: HarnessType.Mock,
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10",
            Options: new Dictionary<string, string>
            {
                ["mock.requireAuth"] = "true",
                ["mock.authTimeoutSeconds"] = "1"
            });

        var outcome = await orchestrator.ExecuteRunAsync(startCmd, cts.Token);
        Assert.Equal(RunOutcome.TimedOut, outcome);

        var completed = Assert.Single(controlPlane.Events.OfType<RunCompletedEvent>(), e => e.RunId == runId);
        Assert.Equal(RunOutcome.TimedOut, completed.Outcome);
        Assert.Equal("RUN_TIMEOUT", completed.ErrorCode);
    }

    [Fact]
    public async Task EndToEnd_CancelWhileWaitingForAuth_TransitionsToCancellingAndCancelled()
    {
        var workspaceDir = Path.Combine(_rootTempDir, "auth-cancel-workspace");
        var runId = Guid.NewGuid();

        await using var proxy = await FakeIpProxyServer.StartAsync("203.0.113.10");
        await using var controlPlane = await TestControlPlaneServer.StartAsync();
        await using var client = CreateChannelClient(controlPlane.BaseUri, runId);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAndReportReadyAsync(cts.Token);

        var orchestrator = CreateOrchestrator(client, proxy.ProxyUri, controlPlane.BaseUri, workspaceDir);
        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "http://git-origin.invalid/repo.git",
            BranchName: "main",
            Prompt: "Cancel during auth",
            HarnessType: HarnessType.Mock,
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10",
            Options: new Dictionary<string, string>
            {
                ["mock.requireAuth"] = "true"
            });

        var runTask = orchestrator.ExecuteRunAsync(startCmd, cts.Token);
        await controlPlane.WaitForAuthRequestAsync(runId, cts.Token);
        await controlPlane.SendCancelAsync(runId, "Cancelled during auth", cts.Token);

        var outcome = await runTask;
        Assert.Equal(RunOutcome.Cancelled, outcome);

        var statuses = controlPlane.Events
            .OfType<RunStatusChangedEvent>()
            .Where(e => e.RunId == runId)
            .Select(e => e.Status)
            .ToArray();
        Assert.Contains(RunStatus.WaitingForAuth, statuses);
        Assert.Contains(RunStatus.Cancelling, statuses);
    }

    [Fact]
    public async Task EndToEnd_UnsupportedHarness_ReportsFailed()
    {
        var workspaceDir = Path.Combine(_rootTempDir, "unsupported-harness-workspace");
        var runId = Guid.NewGuid();

        await using var proxy = await FakeIpProxyServer.StartAsync("203.0.113.10");
        await using var controlPlane = await TestControlPlaneServer.StartAsync();
        await using var client = CreateChannelClient(controlPlane.BaseUri, runId);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAndReportReadyAsync(cts.Token);

        var orchestrator = CreateOrchestrator(client, proxy.ProxyUri, controlPlane.BaseUri, workspaceDir);
        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "http://git-origin.invalid/repo.git",
            BranchName: "main",
            Prompt: "Unsupported harness",
            HarnessType: HarnessType.Agy,
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10");

        var outcome = await orchestrator.ExecuteRunAsync(startCmd, cts.Token);
        Assert.Equal(RunOutcome.Failed, outcome);

        var completed = Assert.Single(controlPlane.Events.OfType<RunCompletedEvent>(), e => e.RunId == runId);
        Assert.Equal("UNSUPPORTED_HARNESS", completed.ErrorCode);
    }

    private static RunnerChannelClient CreateChannelClient(Uri controlPlaneUri, Guid runId) =>
        new(
            new RunnerChannelOptions
            {
                ControlPlaneUrl = controlPlaneUri,
                RunId = runId,
                PodName = $"agent-{runId:N}"[..16],
                AuthToken = $"token-{runId:N}",
                HeartbeatInterval = TimeSpan.FromSeconds(30)
            },
            NullLogger<RunnerChannelClient>.Instance);

    private static RunOrchestrator CreateOrchestrator(
        IRunnerChannelClient client,
        Uri proxyUri,
        Uri controlPlaneUri,
        string workspaceDir)
    {
        var egressGuard = new EgressGuard(
            new EgressGuardOptions
            {
                PrimaryCheckUrl = new Uri("http://ip-check.invalid/ip"),
                FallbackCheckUrl = null,
                Timeout = TimeSpan.FromSeconds(5)
            },
            NullLogger<EgressGuard>.Instance);

        var harnessFactory = new HarnessRegistry([new MockAgentHarness()]);

        return new RunOrchestrator(
            client,
            egressGuard,
            proxyUri,
            controlPlaneUri,
            harnessFactory,
            workspaceDir,
            NullLoggerFactory.Instance);
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup on Windows where git pack handles can linger briefly.
        }
    }

    /// <summary>
    /// Forward HTTP proxy test double that serves the Egress Guard IP check (http://ip-check.invalid/ip).
    /// </summary>
    private sealed class FakeIpProxyServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private FakeIpProxyServer(WebApplication app, Uri proxyUri)
        {
            _app = app;
            ProxyUri = proxyUri;
        }

        public Uri ProxyUri { get; }

        public static async Task<FakeIpProxyServer> StartAsync(string exitIp)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var app = builder.Build();
            app.Run(async context =>
            {
                var host = context.Request.Host.Host;
                var path = context.Request.Path.Value ?? string.Empty;

                if (string.Equals(host, "ip-check.invalid", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith("/ip", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "text/plain";
                    await context.Response.WriteAsync(exitIp);
                    return;
                }

                context.Response.StatusCode = 404;
            });

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            return new FakeIpProxyServer(app, new Uri(address));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestControlPlaneServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HubState _state;

        private TestControlPlaneServer(WebApplication app, Uri baseUri, HubState state)
        {
            _app = app;
            BaseUri = baseUri;
            _state = state;
        }

        public Uri BaseUri { get; }
        public IReadOnlyList<IRunnerEvent> Events => _state.Events.ToArray();

        public static async Task<TestControlPlaneServer> StartAsync()
        {
            var state = new HubState();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(state);
            builder.Services
                .AddSignalR()
                .AddJsonProtocol(o => ProtocolJson.Configure(o.PayloadSerializerOptions));

            var app = builder.Build();
            app.MapHub<TestControlPlaneHub>(ProtocolConstants.RunnerHubPath);
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            return new TestControlPlaneServer(app, new Uri(address), state);
        }

        public async Task WaitForStatusAsync(Guid runId, RunStatus targetStatus, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                if (_state.Events.OfType<RunStatusChangedEvent>().Any(e => e.RunId == runId && e.Status == targetStatus))
                {
                    return;
                }

                await Task.Delay(20, ct);
            }

            ct.ThrowIfCancellationRequested();
        }

        public async Task<AuthRequiredEvent> WaitForAuthRequestAsync(Guid runId, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var evt = _state.Events.OfType<AuthRequiredEvent>().FirstOrDefault(e => e.RunId == runId);
                if (evt is not null)
                {
                    return evt;
                }

                await Task.Delay(20, ct);
            }

            ct.ThrowIfCancellationRequested();
            throw new OperationCanceledException(ct);
        }

        public async Task SendUserMessageAsync(Guid runId, string content, CancellationToken ct)
        {
            var connectionId = _state.RunConnections[runId];
            var hubContext = _app.Services.GetRequiredService<IHubContext<TestControlPlaneHub, IRunnerClient>>();
            await hubContext.Clients.Client(connectionId).ReceiveUserMessageAsync(
                new UserMessageCommand(Guid.NewGuid(), runId, Guid.NewGuid(), content, DateTimeOffset.UtcNow));
        }

        public async Task SendAuthCodeAsync(Guid runId, Guid requestId, string code, CancellationToken ct)
        {
            var connectionId = _state.RunConnections[runId];
            var hubContext = _app.Services.GetRequiredService<IHubContext<TestControlPlaneHub, IRunnerClient>>();
            await hubContext.Clients.Client(connectionId).ReceiveAuthCodeAsync(
                new AuthCodeCommand(Guid.NewGuid(), runId, requestId, code, DateTimeOffset.UtcNow));
        }

        public async Task SendCancelAsync(Guid runId, string reason, CancellationToken ct)
        {
            var connectionId = _state.RunConnections[runId];
            var hubContext = _app.Services.GetRequiredService<IHubContext<TestControlPlaneHub, IRunnerClient>>();
            await hubContext.Clients.Client(connectionId).CancelTaskAsync(
                new CancelTaskCommand(Guid.NewGuid(), runId, reason, DateTimeOffset.UtcNow));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        private sealed class HubState
        {
            public ConcurrentQueue<IRunnerEvent> Events { get; } = new();
            public ConcurrentDictionary<Guid, string> RunConnections { get; } = new();
            public ConcurrentDictionary<Guid, RunStatus> RunStatuses { get; } = new();
        }

        private sealed class TestControlPlaneHub(HubState state) : Hub<IRunnerClient>, IControlPlaneHub
        {
            private Task<EventAck> Accept(IRunnerEvent evt)
            {
                state.RunConnections[evt.RunId] = Context.ConnectionId;
                state.Events.Enqueue(evt);
                return Task.FromResult(new EventAck(evt.EventId, evt.Sequence, Accepted: true, Duplicate: false, evt.Sequence));
            }

            public Task<EventAck> ReportPodReadyAsync(PodReadyEvent evt)
            {
                state.RunStatuses.TryAdd(evt.RunId, RunStatus.Starting);
                return Accept(evt);
            }

            public Task<EventAck> ReportStatusChangedAsync(RunStatusChangedEvent evt)
            {
                var current = state.RunStatuses.GetOrAdd(evt.RunId, RunStatus.Starting);
                if (!IsValidTransition(current, evt.Status))
                {
                    return Task.FromResult(new EventAck(
                        evt.EventId,
                        evt.Sequence,
                        Accepted: false,
                        Duplicate: false,
                        evt.Sequence - 1,
                        EventRejectCode.InvalidTransition,
                        $"Invalid transition {current} -> {evt.Status}"));
                }

                state.RunStatuses[evt.RunId] = evt.Status;
                return Accept(evt);
            }

            public Task<EventAck> ReportLogAsync(RunLogEvent evt) => Accept(evt);
            public Task<EventAck> ReportAgentMessageAsync(AgentMessageEvent evt) => Accept(evt);
            public Task<EventAck> RequestAuthAsync(AuthRequiredEvent evt) => Accept(evt);
            public Task<EventAck> ReportHarnessSessionAsync(HarnessSessionUpdatedEvent evt) => Accept(evt);

            public Task<EventAck> ReportCompletedAsync(RunCompletedEvent evt)
            {
                var current = state.RunStatuses.GetOrAdd(evt.RunId, RunStatus.Starting);
                var target = evt.Outcome.ToRunStatus();
                if (!IsValidTransition(current, target))
                {
                    return Task.FromResult(new EventAck(
                        evt.EventId,
                        evt.Sequence,
                        Accepted: false,
                        Duplicate: false,
                        evt.Sequence - 1,
                        EventRejectCode.InvalidTransition,
                        $"Invalid terminal transition {current} -> {target}"));
                }

                state.RunStatuses[evt.RunId] = target;
                return Accept(evt);
            }

            public Task AckCommandAsync(CommandAck ack) => Task.CompletedTask;
            public Task<HeartbeatAck> HeartbeatAsync(HeartbeatMessage message) =>
                Task.FromResult(new HeartbeatAck(DateTimeOffset.UtcNow));

            private static bool IsValidTransition(RunStatus from, RunStatus to) => (from, to) switch
            {
                (RunStatus.Starting, RunStatus.VerifyingProxy or RunStatus.Failed or RunStatus.Cancelled or RunStatus.TimedOut) => true,
                (RunStatus.VerifyingProxy, RunStatus.PreparingWorkspace or RunStatus.Cancelling or RunStatus.Failed or RunStatus.TimedOut) => true,
                (RunStatus.PreparingWorkspace, RunStatus.Running or RunStatus.Cancelling or RunStatus.Failed or RunStatus.TimedOut) => true,
                (RunStatus.Running, RunStatus.WaitingForAuth or RunStatus.Cancelling or RunStatus.Completed or RunStatus.Failed or RunStatus.TimedOut) => true,
                (RunStatus.WaitingForAuth, RunStatus.Running or RunStatus.Cancelling or RunStatus.Failed or RunStatus.TimedOut) => true,
                (RunStatus.Cancelling, RunStatus.Cancelled or RunStatus.Failed or RunStatus.TimedOut) => true,
                _ => false
            };
        }
    }
}
