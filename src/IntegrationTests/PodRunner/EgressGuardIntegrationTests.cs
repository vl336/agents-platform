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
using PodRunner.Security;
using PodRunner.Services;
using Shared.Protocol;

namespace IntegrationTests.PodRunner;

public sealed class EgressGuardIntegrationTests
{
    [Fact]
    public async Task Orchestrator_WhenProxyReturnsUnexpectedIp_ReportsProxyCheckFailedAndDoesNotStartHarness()
    {
        var runId = Guid.NewGuid();
        const string token = "egress-test-token-1";

        await using var proxyServer = await FakeHttpProxyServer.StartAsync("198.51.100.99");
        await using var signalR = await MinimalSignalRServer.StartAsync();

        var channelOptions = new RunnerChannelOptions
        {
            ControlPlaneUrl = signalR.BaseUri,
            RunId = runId,
            PodName = "agent-egress-fail",
            AuthToken = token,
            HeartbeatInterval = TimeSpan.FromSeconds(30)
        };

        await using var client = new RunnerChannelClient(channelOptions, NullLogger<RunnerChannelClient>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.ConnectAndReportReadyAsync(cts.Token);

        var egressGuard = new EgressGuard(
            new EgressGuardOptions
            {
                PrimaryCheckUrl = new Uri("http://ip-check.invalid/ip"),
                FallbackCheckUrl = null,
                Timeout = TimeSpan.FromSeconds(5)
            },
            NullLogger<EgressGuard>.Instance);

        var orchestrator = new RunOrchestrator(client, egressGuard, proxyServer.ProxyUri, signalR.BaseUri);

        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "https://github.com/vl336/agents-platform.git",
            BranchName: "ershov/test",
            Prompt: "test",
            HarnessType: HarnessType.Mock,
            ProxyProfile: "default",
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10");

        var harnessInvoked = false;
        var outcome = await orchestrator.ExecuteWithEgressGuardAsync(
            startCmd,
            (_, _, _) =>
            {
                harnessInvoked = true;
                return Task.FromResult(RunOutcome.Completed);
            },
            cts.Token);

        Assert.False(harnessInvoked);
        Assert.Equal(RunOutcome.ProxyCheckFailed, outcome);

        var completed = Assert.Single(signalR.Events.OfType<RunCompletedEvent>());
        Assert.Equal(RunOutcome.ProxyCheckFailed, completed.Outcome);
        Assert.Equal("EXIT_IP_MISMATCH", completed.ErrorCode);
        Assert.Contains("198.51.100.99", completed.ErrorMessage);
        Assert.Contains(signalR.Events.OfType<RunLogEvent>(), l => l.Source == RunLogSource.EgressGuard && l.Level == RunLogLevel.Error);
    }

    [Fact]
    public async Task Orchestrator_WhenProxyMatchesExpectedIp_InvokesHarnessWithProxyEnvironment()
    {
        var runId = Guid.NewGuid();
        const string token = "egress-test-token-2";

        await using var proxyServer = await FakeHttpProxyServer.StartAsync("203.0.113.10");
        await using var signalR = await MinimalSignalRServer.StartAsync();

        var channelOptions = new RunnerChannelOptions
        {
            ControlPlaneUrl = signalR.BaseUri,
            RunId = runId,
            PodName = "agent-egress-ok",
            AuthToken = token,
            HeartbeatInterval = TimeSpan.FromSeconds(30)
        };

        await using var client = new RunnerChannelClient(channelOptions, NullLogger<RunnerChannelClient>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.ConnectAndReportReadyAsync(cts.Token);

        var egressGuard = new EgressGuard(
            new EgressGuardOptions
            {
                PrimaryCheckUrl = new Uri("http://ip-check.invalid/ip"),
                FallbackCheckUrl = null,
                Timeout = TimeSpan.FromSeconds(5)
            },
            NullLogger<EgressGuard>.Instance);

        var orchestrator = new RunOrchestrator(client, egressGuard, proxyServer.ProxyUri, signalR.BaseUri);

        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "https://github.com/vl336/agents-platform.git",
            BranchName: "ershov/test",
            Prompt: "test",
            HarnessType: HarnessType.Mock,
            ProxyProfile: "default",
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10");

        IReadOnlyDictionary<string, string>? capturedProxyEnv = null;
        var outcome = await orchestrator.ExecuteWithEgressGuardAsync(
            startCmd,
            async (_, proxyEnv, ct) =>
            {
                capturedProxyEnv = proxyEnv;
                await client.SendCompletedAsync(RunOutcome.Completed, summary: "ok", cancellationToken: ct);
                return RunOutcome.Completed;
            },
            cts.Token);

        Assert.Equal(RunOutcome.Completed, outcome);
        Assert.NotNull(capturedProxyEnv);
        Assert.Equal(proxyServer.ProxyUri.GetLeftPart(UriPartial.Authority), capturedProxyEnv!["HTTP_PROXY"]);
        Assert.Equal(proxyServer.ProxyUri.GetLeftPart(UriPartial.Authority), capturedProxyEnv["HTTPS_PROXY"]);
        Assert.Contains(".cluster.local", capturedProxyEnv["NO_PROXY"]);
        Assert.Contains(signalR.BaseUri.Host, capturedProxyEnv["NO_PROXY"]);
    }

    [Fact]
    public async Task Orchestrator_WhenProxyUnavailableOrTimesOut_ReportsProxyCheckFailedAndDoesNotStartHarness()
    {
        var runId = Guid.NewGuid();
        await using var hangingProxy = await FakeHttpProxyServer.StartHangingAsync();
        await using var signalR = await MinimalSignalRServer.StartAsync();

        var channelOptions = new RunnerChannelOptions
        {
            ControlPlaneUrl = signalR.BaseUri,
            RunId = runId,
            PodName = "agent-egress-timeout",
            AuthToken = "egress-test-token-3",
            HeartbeatInterval = TimeSpan.FromSeconds(30)
        };

        await using var client = new RunnerChannelClient(channelOptions, NullLogger<RunnerChannelClient>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.ConnectAndReportReadyAsync(cts.Token);

        var egressGuard = new EgressGuard(
            new EgressGuardOptions
            {
                PrimaryCheckUrl = new Uri("http://ip-check.invalid/ip"),
                FallbackCheckUrl = null,
                Timeout = TimeSpan.FromMilliseconds(200)
            },
            NullLogger<EgressGuard>.Instance);

        var orchestrator = new RunOrchestrator(client, egressGuard, hangingProxy.ProxyUri, signalR.BaseUri);

        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "https://github.com/vl336/agents-platform.git",
            BranchName: "ershov/test",
            Prompt: "test",
            HarnessType: HarnessType.Mock,
            ProxyProfile: "default",
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10");

        var harnessInvoked = false;
        var outcome = await orchestrator.ExecuteWithEgressGuardAsync(
            startCmd,
            (_, _, _) =>
            {
                harnessInvoked = true;
                return Task.FromResult(RunOutcome.Completed);
            },
            cts.Token);

        Assert.False(harnessInvoked);
        Assert.Equal(RunOutcome.ProxyCheckFailed, outcome);

        var completed = Assert.Single(signalR.Events.OfType<RunCompletedEvent>());
        Assert.Equal("PROXY_TIMEOUT", completed.ErrorCode);
    }

    [Fact]
    public async Task RunnerChannelClient_ConnectsOverWebSocket_EvenWhenHttpProxyPointsToUnreachablePort()
    {
        var previousHttpProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
        try
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://127.0.0.1:1");
            await using var signalR = await MinimalSignalRServer.StartAsync();

            var options = new RunnerChannelOptions
            {
                ControlPlaneUrl = signalR.BaseUri,
                RunId = Guid.NewGuid(),
                PodName = "agent-ws-bypass",
                AuthToken = "ws-bypass-token",
                HeartbeatInterval = TimeSpan.FromSeconds(30)
            };

            await using var client = new RunnerChannelClient(options, NullLogger<RunnerChannelClient>.Instance);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            await client.ConnectAndReportReadyAsync(cts.Token);
            Assert.True(client.IsConnected);
            Assert.Single(signalR.Events.OfType<PodReadyEvent>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", previousHttpProxy);
        }
    }

    private sealed class FakeHttpProxyServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private FakeHttpProxyServer(WebApplication app, Uri proxyUri)
        {
            _app = app;
            ProxyUri = proxyUri;
        }

        public Uri ProxyUri { get; }

        public static async Task<FakeHttpProxyServer> StartAsync(string exitIpToReturn)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var app = builder.Build();
            app.Run(async context =>
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/plain";
                await context.Response.WriteAsync(exitIpToReturn);
            });

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            return new FakeHttpProxyServer(app, new Uri(address));
        }

        public static async Task<FakeHttpProxyServer> StartHangingAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var app = builder.Build();
            app.Run(async context =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
            });

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            return new FakeHttpProxyServer(app, new Uri(address));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class MinimalSignalRServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentQueue<IRunnerEvent> _events;

        private MinimalSignalRServer(WebApplication app, Uri baseUri, ConcurrentQueue<IRunnerEvent> events)
        {
            _app = app;
            BaseUri = baseUri;
            _events = events;
        }

        public Uri BaseUri { get; }
        public IReadOnlyList<IRunnerEvent> Events => _events.ToArray();

        public static async Task<MinimalSignalRServer> StartAsync()
        {
            var events = new ConcurrentQueue<IRunnerEvent>();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(events);
            builder.Services
                .AddSignalR()
                .AddJsonProtocol(o => ProtocolJson.Configure(o.PayloadSerializerOptions));

            var app = builder.Build();
            app.MapHub<RecordingHub>(ProtocolConstants.RunnerHubPath);
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            return new MinimalSignalRServer(app, new Uri(address), events);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        private sealed class RecordingHub(ConcurrentQueue<IRunnerEvent> events) : Hub<IRunnerClient>, IControlPlaneHub
        {
            private Task<EventAck> Accept(IRunnerEvent evt)
            {
                events.Enqueue(evt);
                return Task.FromResult(new EventAck(evt.EventId, evt.Sequence, Accepted: true, Duplicate: false, evt.Sequence));
            }

            public Task<EventAck> ReportPodReadyAsync(PodReadyEvent evt) => Accept(evt);
            public Task<EventAck> ReportStatusChangedAsync(RunStatusChangedEvent evt) => Accept(evt);
            public Task<EventAck> ReportLogAsync(RunLogEvent evt) => Accept(evt);
            public Task<EventAck> ReportAgentMessageAsync(AgentMessageEvent evt) => Accept(evt);
            public Task<EventAck> RequestAuthAsync(AuthRequiredEvent evt) => Accept(evt);
            public Task<EventAck> RequestUserInputAsync(UserInputRequiredEvent evt) => Accept(evt);
            public Task<EventAck> ReportSessionStateAsync(SessionStateUpdatedEvent evt) => Accept(evt);
            public Task<EventAck> ReportCompletedAsync(RunCompletedEvent evt) => Accept(evt);
            public Task AckCommandAsync(CommandAck ack) => Task.CompletedTask;
            public Task<HeartbeatAck> HeartbeatAsync(HeartbeatMessage message) =>
                Task.FromResult(new HeartbeatAck(DateTimeOffset.UtcNow));
        }
    }
}
