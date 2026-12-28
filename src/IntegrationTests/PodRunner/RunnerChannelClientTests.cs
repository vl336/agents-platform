using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Client;
using Shared.Protocol;

namespace IntegrationTests.PodRunner;

public sealed class RunnerChannelClientTests
{
    [Fact]
    public async Task Connect_StartTask_LiveMessage_Events_And_Reconnect_WorksEndToEnd()
    {
        var runId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        const string initialToken = "runner-token-v1";

        await using var server = await TestSignalRServer.StartAsync(initialToken);
        var options = new RunnerChannelOptions
        {
            ControlPlaneUrl = server.BaseUri,
            RunId = runId,
            PodName = "agent-pod-01",
            AuthToken = initialToken,
            HeartbeatInterval = TimeSpan.FromSeconds(30),
            ReconnectDelays = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)]
        };

        var capturingLogger = new CapturingLogger<RunnerChannelClient>();
        await using var client = new RunnerChannelClient(options, capturingLogger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // 1. Connect and report PodReady
        await client.ConnectAndReportReadyAsync(cts.Token);

        Assert.True(client.IsConnected);
        Assert.Contains($"{ProtocolConstants.AuthorizationScheme} {initialToken}", server.State.ObservedAuthHeaders);
        Assert.Single(server.State.ReceivedEvents.OfType<PodReadyEvent>());

        // 2. Server sends StartTaskCommand -> runner receives & acks
        var startCmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            TaskId: taskId,
            RepositoryUrl: "https://github.com/vl336/agents-platform.git",
            BranchName: "ershov/test",
            Prompt: "Implement feature",
            HarnessType: HarnessType.Mock,
            ProxyProfile: "default",
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: "203.0.113.10");

        await server.HubContext.Clients.All.StartTaskAsync(startCmd);

        var receivedStart = await client.Commands.ReadAsync(cts.Token);
        Assert.Equal(startCmd, receivedStart);
        await WaitUntilAsync(() => server.State.CommandAcks.Any(a => a.CommandId == startCmd.CommandId && a.Accepted && !a.Duplicate), cts.Token);

        // 3. Runner sends status & log while connected
        await client.SendStatusChangedAsync(RunStatus.Running, "Started harness", cts.Token);
        await client.SendLogAsync(RunLogLevel.Info, RunLogSource.Harness, "Step 1 complete", cts.Token);

        await WaitUntilAsync(() => server.State.ReceivedEvents.Count >= 3, cts.Token);

        // 4. Server sends a live user message while running -> runner receives & acks
        var liveMsg = new UserMessageCommand(
            CommandId: Guid.NewGuid(),
            RunId: runId,
            MessageId: Guid.NewGuid(),
            Content: "Please also add tests",
            SentAt: DateTimeOffset.UtcNow);

        await server.HubContext.Clients.All.ReceiveUserMessageAsync(liveMsg);
        var receivedMsg = await client.Commands.ReadAsync(cts.Token);
        Assert.Equal(liveMsg, receivedMsg);
        await WaitUntilAsync(() => server.State.CommandAcks.Any(a => a.CommandId == liveMsg.CommandId && a.Accepted && !a.Duplicate), cts.Token);

        // 5. Simulate abrupt connection drop from server side
        var connectionsBeforeDrop = server.State.ConnectionCount;
        server.State.AbortActiveConnection();

        // Enqueue events during outage -> must be buffered and flushed in strict Sequence order after reconnect
        await client.SendLogAsync(RunLogLevel.Info, RunLogSource.Harness, "Buffered during disconnect", cts.Token);
        var agentMsgId = Guid.NewGuid();
        await client.SendAgentMessageAsync(agentMsgId, "Recovered after reconnect", isFinal: false, cts.Token);

        // Wait for automatic reconnect and delivery of buffered events
        await WaitUntilAsync(() => server.State.ConnectionCount > connectionsBeforeDrop, cts.Token);
        await WaitUntilAsync(
            () => server.State.ReceivedEvents.OfType<AgentMessageEvent>().Any(e => e.MessageId == agentMsgId),
            cts.Token);

        // Verify strict contiguous Sequence numbers (1..N) with no gaps or duplicates
        var sequences = server.State.ReceivedEvents.Select(e => e.Sequence).ToArray();
        Assert.Equal(Enumerable.Range(1, sequences.Length).Select(i => (long)i).ToArray(), sequences);

        // 6. Server redelivers already-processed UserMessageCommand -> deduplicated with Duplicate=true ack
        await server.HubContext.Clients.All.ReceiveUserMessageAsync(liveMsg);
        await WaitUntilAsync(() => server.State.CommandAcks.Any(a => a.CommandId == liveMsg.CommandId && a.Duplicate), cts.Token);
        Assert.False(client.Commands.TryRead(out _));

        // 7. Auth code and cancel commands
        var authReqId = Guid.NewGuid();
        await client.RequestAuthAsync(authReqId, "https://auth.example.test/login", "Enter code", cancellationToken: cts.Token);
        var authCodeCmd = new AuthCodeCommand(Guid.NewGuid(), runId, authReqId, "SECRET-AUTH-CODE-123", DateTimeOffset.UtcNow);
        await server.HubContext.Clients.All.ReceiveAuthCodeAsync(authCodeCmd);
        var receivedAuth = await client.Commands.ReadAsync(cts.Token);
        Assert.Equal(authCodeCmd, receivedAuth);

        var cancelCmd = new CancelTaskCommand(Guid.NewGuid(), runId, "User requested cancel", DateTimeOffset.UtcNow);
        await server.HubContext.Clients.All.CancelTaskAsync(cancelCmd);
        var receivedCancel = await client.Commands.ReadAsync(cts.Token);
        Assert.Equal(cancelCmd, receivedCancel);
        Assert.True(client.CancellationRequestedToken.IsCancellationRequested);

        // 8. Complete run cleanly & verify AuthCodeCommand.Code was never logged (ADR-002 §2)
        await client.SendCompletedAsync(RunOutcome.Cancelled, summary: "Cancelled cleanly", cancellationToken: cts.Token);
        Assert.Equal(RunStatus.Cancelled, client.CurrentStatus);
        Assert.Equal("User requested cancel", client.CancellationReason);
        Assert.Contains(server.State.ReceivedEvents.OfType<RunCompletedEvent>(), e => e.Outcome == RunOutcome.Cancelled);
        Assert.DoesNotContain(capturingLogger.Messages, m => m.Contains("SECRET-AUTH-CODE-123", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LogBufferOverflow_DuringDisconnect_DropsLogsBeforeSequenceAndEmitsTruncationMarker()
    {
        var runId = Guid.NewGuid();
        const string token = "runner-token-overflow";

        await using var server = await TestSignalRServer.StartAsync(token);
        var options = new RunnerChannelOptions
        {
            ControlPlaneUrl = server.BaseUri,
            RunId = runId,
            PodName = "agent-pod-overflow",
            AuthToken = token,
            MaxPendingEvents = 3,
            HeartbeatInterval = TimeSpan.FromSeconds(30),
            ReconnectDelays = [TimeSpan.FromMilliseconds(150)]
        };

        await using var client = new RunnerChannelClient(options, NullLogger<RunnerChannelClient>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await client.ConnectAndReportReadyAsync(cts.Token);

        // Force disconnect and flood logs beyond MaxPendingEvents (3)
        server.State.AbortActiveConnection();
        await WaitUntilAsync(() => !client.IsConnected, cts.Token);

        for (var i = 0; i < 10; i++)
        {
            await client.SendLogAsync(RunLogLevel.Info, RunLogSource.Harness, $"log-{i}", cts.Token);
        }

        // Wait for reconnect + flush + truncation marker + completion
        await client.SendCompletedAsync(RunOutcome.Completed, summary: "done", cancellationToken: cts.Token);

        var events = server.State.ReceivedEvents;
        var sequences = events.Select(e => e.Sequence).ToArray();
        Assert.Equal(Enumerable.Range(1, sequences.Length).Select(i => (long)i).ToArray(), sequences);
        Assert.Contains(
            events.OfType<RunLogEvent>(),
            e => e.Level == RunLogLevel.Warning && e.Text.Contains("truncated", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task UnrecoverableSequenceGap_FailsPendingEventsWithoutTightLoop()
    {
        var runId = Guid.NewGuid();
        const string token = "runner-token-gap";

        await using var server = await TestSignalRServer.StartAsync(token);
        var options = new RunnerChannelOptions
        {
            ControlPlaneUrl = server.BaseUri,
            RunId = runId,
            PodName = "agent-pod-gap",
            AuthToken = token,
            HeartbeatInterval = TimeSpan.FromSeconds(30)
        };

        await using var client = new RunnerChannelClient(options, NullLogger<RunnerChannelClient>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await client.ConnectAndReportReadyAsync(cts.Token);

        // Simulate server reporting an unrecoverable SequenceGap on the next event
        server.State.ForceSequenceGapOnNextEvent = true;

        var ex = await Assert.ThrowsAsync<RunnerProtocolException>(
            () => client.SendCompletedAsync(RunOutcome.Completed, cancellationToken: cts.Token));

        Assert.Equal(EventRejectCode.SequenceGap, ex.RejectCode);
    }

    [Fact]
    public async Task Reconnect_WithRevokedToken401_StopsReconnectingAndFailsPending()
    {
        var runId = Guid.NewGuid();
        const string token = "runner-token-revoked";

        await using var server = await TestSignalRServer.StartAsync(token);
        var options = new RunnerChannelOptions
        {
            ControlPlaneUrl = server.BaseUri,
            RunId = runId,
            PodName = "agent-pod-401",
            AuthToken = token,
            HeartbeatInterval = TimeSpan.FromSeconds(30),
            ReconnectDelays = [TimeSpan.FromMilliseconds(50)]
        };

        await using var client = new RunnerChannelClient(options, NullLogger<RunnerChannelClient>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await client.ConnectAndReportReadyAsync(cts.Token);

        // Revoke token on server and drop connection -> reconnect gets 401 and must stop
        server.State.ValidTokens.Clear();
        server.State.AbortActiveConnection();

        await WaitUntilAsync(() => !client.IsConnected, cts.Token);
        await Task.Delay(300, cts.Token);

        Assert.False(client.IsConnected);
        Assert.Equal(1, server.State.ConnectionCount);
    }

    [Fact]
    public async Task Connect_ProtocolVersionMismatch_ThrowsRunnerProtocolExceptionAndStops()
    {
        var runId = Guid.NewGuid();
        const string token = "runner-token-v1";

        await using var server = await TestSignalRServer.StartAsync(token);
        server.State.RejectPodReadyWith = EventRejectCode.ProtocolVersionMismatch;

        var options = new RunnerChannelOptions
        {
            ControlPlaneUrl = server.BaseUri,
            RunId = runId,
            PodName = "agent-pod-bad-ver",
            AuthToken = token,
            ProtocolVersion = "2.0"
        };

        var capturingLogger = new CapturingLogger<RunnerChannelClient>();
        await using var client = new RunnerChannelClient(options, capturingLogger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var ex = await Assert.ThrowsAsync<RunnerProtocolException>(() => client.ConnectAndReportReadyAsync(cts.Token));

        Assert.Equal(EventRejectCode.ProtocolVersionMismatch, ex.RejectCode);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Heartbeat_RotatesAuthToken_AndSignalsCancelRequested()
    {
        var runId = Guid.NewGuid();
        const string tokenV1 = "runner-token-v1";
        const string tokenV2 = "runner-token-v2";

        await using var server = await TestSignalRServer.StartAsync(tokenV1, tokenV2);
        server.State.NextHeartbeatAck = new HeartbeatAck(
            ServerTime: DateTimeOffset.UtcNow,
            CancelRequested: true,
            LastCommittedSequence: 1,
            RefreshedToken: tokenV2);

        var options = new RunnerChannelOptions
        {
            ControlPlaneUrl = server.BaseUri,
            RunId = runId,
            PodName = "agent-pod-hb",
            AuthToken = tokenV1,
            HeartbeatInterval = TimeSpan.FromMilliseconds(100),
            ReconnectDelays = [TimeSpan.FromMilliseconds(50)]
        };

        var capturingLogger = new CapturingLogger<RunnerChannelClient>();
        await using var client = new RunnerChannelClient(options, capturingLogger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await client.ConnectAndReportReadyAsync(cts.Token);

        // Wait for heartbeat to fire, rotate token, and signal cancellation
        await WaitUntilAsync(() => client.CancellationRequestedToken.IsCancellationRequested, cts.Token);

        // Abort connection so client reconnects using the rotated token
        server.State.AbortActiveConnection();
        await WaitUntilAsync(
            () => server.State.ObservedAuthHeaders.Contains($"{ProtocolConstants.AuthorizationScheme} {tokenV2}"),
            cts.Token);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        while (!predicate())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(25, ct);
        }
    }

    private sealed class TestServerState
    {
        private readonly Lock _eventLock = new();
        private readonly HashSet<Guid> _seenEventIds = [];
        private readonly List<IRunnerEvent> _receivedEvents = [];
        private IConnectionLifetimeFeature? _activeLifetime;
        private long _lastCommittedSequence;

        public HashSet<string> ValidTokens { get; } = [];
        public ConcurrentBag<string> ObservedAuthHeaders { get; } = [];
        public ConcurrentQueue<CommandAck> CommandAcks { get; } = new();
        public int ConnectionCount;
        public EventRejectCode? RejectPodReadyWith { get; set; }
        public bool ForceSequenceGapOnNextEvent { get; set; }
        public HeartbeatAck? NextHeartbeatAck { get; set; }

        public IReadOnlyList<IRunnerEvent> ReceivedEvents
        {
            get
            {
                lock (_eventLock)
                {
                    return _receivedEvents.ToArray();
                }
            }
        }

        public void SetActiveConnection(IConnectionLifetimeFeature? lifetime)
        {
            Interlocked.Increment(ref ConnectionCount);
            if (lifetime is not null)
            {
                Volatile.Write(ref _activeLifetime, lifetime);
            }
        }

        public void AbortActiveConnection()
        {
            Volatile.Read(ref _activeLifetime)?.Abort();
        }

        public EventAck RecordEvent(IRunnerEvent evt)
        {
            lock (_eventLock)
            {
                if (_seenEventIds.Contains(evt.EventId))
                {
                    return new EventAck(evt.EventId, evt.Sequence, Accepted: true, Duplicate: true, _lastCommittedSequence);
                }

                if (evt is PodReadyEvent && RejectPodReadyWith is { } rejectCode)
                {
                    return new EventAck(evt.EventId, evt.Sequence, Accepted: false, Duplicate: false, _lastCommittedSequence, rejectCode, "Rejected by test server");
                }

                if (ForceSequenceGapOnNextEvent)
                {
                    ForceSequenceGapOnNextEvent = false;
                    return new EventAck(evt.EventId, evt.Sequence, Accepted: false, Duplicate: false, 0, EventRejectCode.SequenceGap, "Simulated unrecoverable gap");
                }

                if (evt.Sequence > _lastCommittedSequence + 1)
                {
                    return new EventAck(evt.EventId, evt.Sequence, Accepted: false, Duplicate: false, _lastCommittedSequence, EventRejectCode.SequenceGap, "Gap");
                }

                _seenEventIds.Add(evt.EventId);
                _receivedEvents.Add(evt);
                if (evt.Sequence > _lastCommittedSequence)
                {
                    _lastCommittedSequence = evt.Sequence;
                }

                return new EventAck(evt.EventId, evt.Sequence, Accepted: true, Duplicate: false, _lastCommittedSequence);
            }
        }

        public long LastCommittedSequence
        {
            get
            {
                lock (_eventLock)
                {
                    return _lastCommittedSequence;
                }
            }
        }
    }

    private sealed class TestControlPlaneHub(TestServerState state) : Hub<IRunnerClient>, IControlPlaneHub
    {
        public override Task OnConnectedAsync()
        {
            var httpContext = Context.GetHttpContext();
            var authHeader = httpContext?.Request.Headers.Authorization.ToString() ?? string.Empty;
            if (!string.IsNullOrEmpty(authHeader))
            {
                state.ObservedAuthHeaders.Add(authHeader);
            }

            state.SetActiveConnection(httpContext?.Features.Get<IConnectionLifetimeFeature>());
            return base.OnConnectedAsync();
        }

        public Task<EventAck> ReportPodReadyAsync(PodReadyEvent evt) => Task.FromResult(state.RecordEvent(evt));
        public Task<EventAck> ReportStatusChangedAsync(RunStatusChangedEvent evt) => Task.FromResult(state.RecordEvent(evt));
        public Task<EventAck> ReportLogAsync(RunLogEvent evt) => Task.FromResult(state.RecordEvent(evt));
        public Task<EventAck> ReportAgentMessageAsync(AgentMessageEvent evt) => Task.FromResult(state.RecordEvent(evt));
        public Task<EventAck> RequestAuthAsync(AuthRequiredEvent evt) => Task.FromResult(state.RecordEvent(evt));
        public Task<EventAck> RequestUserInputAsync(UserInputRequiredEvent evt) => Task.FromResult(state.RecordEvent(evt));
        public Task<EventAck> ReportSessionStateAsync(SessionStateUpdatedEvent evt) => Task.FromResult(state.RecordEvent(evt));
        public Task<EventAck> ReportCompletedAsync(RunCompletedEvent evt) => Task.FromResult(state.RecordEvent(evt));

        public Task AckCommandAsync(CommandAck ack)
        {
            state.CommandAcks.Enqueue(ack);
            return Task.CompletedTask;
        }

        public Task<HeartbeatAck> HeartbeatAsync(HeartbeatMessage message)
        {
            if (state.NextHeartbeatAck is { } custom)
            {
                return Task.FromResult(custom);
            }

            return Task.FromResult(new HeartbeatAck(
                ServerTime: DateTimeOffset.UtcNow,
                CancelRequested: false,
                LastCommittedSequence: state.LastCommittedSequence));
        }
    }

    private sealed class TestSignalRServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private TestSignalRServer(WebApplication app, Uri baseUri, TestServerState state)
        {
            _app = app;
            BaseUri = baseUri;
            State = state;
            HubContext = app.Services.GetRequiredService<IHubContext<TestControlPlaneHub, IRunnerClient>>();
        }

        public Uri BaseUri { get; }
        public TestServerState State { get; }
        public IHubContext<TestControlPlaneHub, IRunnerClient> HubContext { get; }

        public static async Task<TestSignalRServer> StartAsync(params string[] validTokens)
        {
            var state = new TestServerState();
            foreach (var token in validTokens)
            {
                state.ValidTokens.Add(token);
            }

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(state);
            builder.Services
                .AddSignalR(options => options.MaximumReceiveMessageSize = ProtocolConstants.MaxMessageSizeBytes)
                .AddJsonProtocol(options => ProtocolJson.Configure(options.PayloadSerializerOptions));

            var app = builder.Build();

            // Enforce Bearer token check on hub requests
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments(ProtocolConstants.RunnerHubPath))
                {
                    var header = context.Request.Headers.Authorization.ToString();
                    var expectedPrefix = $"{ProtocolConstants.AuthorizationScheme} ";
                    var token = header.StartsWith(expectedPrefix, StringComparison.Ordinal)
                        ? header[expectedPrefix.Length..]
                        : null;

                    if (token is null || !state.ValidTokens.Contains(token))
                    {
                        context.Response.StatusCode = 401;
                        return;
                    }
                }

                await next();
            });

            app.MapHub<TestControlPlaneHub>(ProtocolConstants.RunnerHubPath);
            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            var address = addresses.Addresses.First();
            return new TestSignalRServer(app, new Uri(address), state);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentBag<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
