using ControlPlane.RunnerChannel;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public sealed class RunnerConnectionRegistryTests
{
    [Fact]
    public void RegisterConnection_WhenReplacingExistingConnection_AbortsPreviousAndReturnsOldId()
    {
        var hubContext = new RecordingHubContext();
        using var registry = new RunnerConnectionRegistry(hubContext, NullLogger<RunnerConnectionRegistry>.Instance);
        var runId = Guid.NewGuid();
        var firstAborted = false;
        var secondAborted = false;

        var firstPrevious = registry.RegisterConnection(runId, "conn-1", () => firstAborted = true);
        var secondPrevious = registry.RegisterConnection(runId, "conn-2", () => secondAborted = true);

        Assert.Null(firstPrevious);
        Assert.Equal("conn-1", secondPrevious);
        Assert.True(firstAborted);
        Assert.False(secondAborted);
    }

    [Fact]
    public void RegisterConnection_SameConnectionId_DoesNotAbortSelf()
    {
        var hubContext = new RecordingHubContext();
        using var registry = new RunnerConnectionRegistry(hubContext, NullLogger<RunnerConnectionRegistry>.Instance);
        var runId = Guid.NewGuid();
        var aborted = false;

        registry.RegisterConnection(runId, "conn-1", () => aborted = true);
        var previous = registry.RegisterConnection(runId, "conn-1", () => aborted = true);

        Assert.Null(previous);
        Assert.False(aborted);
    }

    [Fact]
    public async Task UnregisterConnection_StaleConnectionId_DoesNotClearCurrentConnection()
    {
        var hubContext = new RecordingHubContext();
        using var registry = new RunnerConnectionRegistry(hubContext, NullLogger<RunnerConnectionRegistry>.Instance);
        var runId = Guid.NewGuid();

        registry.RegisterConnection(runId, "conn-1", () => { });
        registry.RegisterConnection(runId, "conn-2", () => { });
        registry.UnregisterConnection(runId, "conn-1");

        var cmd = CreateUserMessage(runId, "hello");
        var enqueued = await registry.EnqueueAndSendAsync(runId, cmd);

        Assert.True(enqueued);
        var sent = Assert.Single(hubContext.SentCommands);
        Assert.Equal("conn-2", sent.ConnectionId);
        Assert.Equal(cmd.CommandId, sent.Command.CommandId);
    }

    [Fact]
    public async Task EnqueueAndSendAsync_WhenDisconnected_BuffersAndReplaysInFifoOrderUntilAcked()
    {
        var hubContext = new RecordingHubContext();
        using var registry = new RunnerConnectionRegistry(hubContext, NullLogger<RunnerConnectionRegistry>.Instance);
        var runId = Guid.NewGuid();
        var first = CreateUserMessage(runId, "first");
        var second = CreateUserMessage(runId, "second");

        Assert.True(await registry.EnqueueAndSendAsync(runId, first));
        Assert.True(await registry.EnqueueAndSendAsync(runId, first)); // duplicate CommandId
        Assert.True(await registry.EnqueueAndSendAsync(runId, second));
        Assert.Empty(hubContext.SentCommands);

        registry.RegisterConnection(runId, "conn-1", () => { });
        await registry.ReplayPendingCommandsAsync(runId);

        Assert.Equal(2, hubContext.SentCommands.Count);
        Assert.Equal(first.CommandId, hubContext.SentCommands[0].Command.CommandId);
        Assert.Equal(second.CommandId, hubContext.SentCommands[1].Command.CommandId);

        registry.AcknowledgeCommand(runId, first.CommandId);
        hubContext.SentCommands.Clear();

        await registry.ReplayPendingCommandsAsync(runId);

        var replayed = Assert.Single(hubContext.SentCommands);
        Assert.Equal(second.CommandId, replayed.Command.CommandId);
    }

    [Fact]
    public async Task EnqueueAndSendAsync_WhenDeliveryFails_KeepsCommandQueuedForReplay()
    {
        var hubContext = new RecordingHubContext { ThrowOnSend = true };
        using var registry = new RunnerConnectionRegistry(hubContext, NullLogger<RunnerConnectionRegistry>.Instance);
        var runId = Guid.NewGuid();
        var cmd = CreateUserMessage(runId, "retry-me");

        registry.RegisterConnection(runId, "conn-1", () => { });
        var enqueued = await registry.EnqueueAndSendAsync(runId, cmd);

        Assert.True(enqueued);
        Assert.Empty(hubContext.SentCommands);

        hubContext.ThrowOnSend = false;
        registry.RegisterConnection(runId, "conn-2", () => { });
        await registry.ReplayPendingCommandsAsync(runId);

        var replayed = Assert.Single(hubContext.SentCommands);
        Assert.Equal("conn-2", replayed.ConnectionId);
        Assert.Equal(cmd.CommandId, replayed.Command.CommandId);
    }

    [Fact]
    public async Task CloseRun_ClearsPendingCommandsRejectsNewEnqueuesAndOptionallyAbortsConnection()
    {
        var hubContext = new RecordingHubContext();
        using var registry = new RunnerConnectionRegistry(hubContext, NullLogger<RunnerConnectionRegistry>.Instance);
        var runId = Guid.NewGuid();
        var aborted = false;

        var auth = new AuthCodeCommand(Guid.NewGuid(), runId, Guid.NewGuid(), "secret-code", DateTimeOffset.UtcNow);
        Assert.True(await registry.EnqueueAndSendAsync(runId, auth));

        registry.RegisterConnection(runId, "conn-1", () => aborted = true);
        registry.CloseRun(runId, abortActiveConnection: true);

        Assert.True(aborted);
        Assert.False(await registry.EnqueueAndSendAsync(runId, CreateUserMessage(runId, "after-close")));

        await registry.ReplayPendingCommandsAsync(runId);
        Assert.Empty(hubContext.SentCommands);
    }

    [Fact]
    public async Task CloseRun_WithoutAbort_PreservesActiveConnectionButClearsQueueAndRejectsNewCommands()
    {
        var hubContext = new RecordingHubContext();
        using var registry = new RunnerConnectionRegistry(hubContext, NullLogger<RunnerConnectionRegistry>.Instance);
        var runId = Guid.NewGuid();
        var aborted = false;

        Assert.True(await registry.EnqueueAndSendAsync(runId, CreateUserMessage(runId, "pending")));
        registry.RegisterConnection(runId, "conn-1", () => aborted = true);

        registry.CloseRun(runId, abortActiveConnection: false);

        Assert.False(aborted);
        Assert.False(await registry.EnqueueAndSendAsync(runId, CreateUserMessage(runId, "after-close")));
        await registry.ReplayPendingCommandsAsync(runId);
        Assert.Empty(hubContext.SentCommands);
    }

    [Fact]
    public async Task EnqueueAndSendAsync_DispatchesAllCommandTypesAndNeverLogsAuthCodeOnFailure()
    {
        var hubContext = new RecordingHubContext();
        var logger = new RecordingLogger<RunnerConnectionRegistry>();
        using var registry = new RunnerConnectionRegistry(hubContext, logger);
        var runId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        const string secretCode = "SUPER-SECRET-AUTH-CODE-987654";

        registry.RegisterConnection(runId, "conn-1", () => { });

        var start = new StartTaskCommand(Guid.NewGuid(), runId, taskId, "https://example.com/repo.git", "main", "hi", HarnessType.Mock, DateTimeOffset.UtcNow);
        var msg = CreateUserMessage(runId, "hello");
        var cancel = new CancelTaskCommand(Guid.NewGuid(), runId, "stop", DateTimeOffset.UtcNow);
        var auth = new AuthCodeCommand(Guid.NewGuid(), runId, Guid.NewGuid(), secretCode, DateTimeOffset.UtcNow);

        Assert.True(await registry.EnqueueAndSendAsync(runId, start));
        Assert.True(await registry.EnqueueAndSendAsync(runId, msg));
        Assert.True(await registry.EnqueueAndSendAsync(runId, cancel));
        Assert.Equal(3, hubContext.SentCommands.Count);

        hubContext.ThrowOnSend = true;
        Assert.True(await registry.EnqueueAndSendAsync(runId, auth));

        Assert.NotEmpty(logger.Messages);
        Assert.All(logger.Messages, m => Assert.DoesNotContain(secretCode, m, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReplayPendingCommandsAsync_StopsWhenCancellationTokenIsCancelledMidReplay()
    {
        using var cts = new CancellationTokenSource();
        var hubContext = new RecordingHubContext
        {
            OnSend = _ => cts.Cancel()
        };
        using var registry = new RunnerConnectionRegistry(hubContext, NullLogger<RunnerConnectionRegistry>.Instance);
        var runId = Guid.NewGuid();

        Assert.True(await registry.EnqueueAndSendAsync(runId, CreateUserMessage(runId, "first")));
        Assert.True(await registry.EnqueueAndSendAsync(runId, CreateUserMessage(runId, "second")));

        registry.RegisterConnection(runId, "conn-1", () => { });

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => registry.ReplayPendingCommandsAsync(runId, cts.Token));

        Assert.Single(hubContext.SentCommands);
    }

    [Fact]
    public async Task CloseRun_TombstoneExpiresAfterTtl()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero));
        var hubContext = new RecordingHubContext();
        using var registry = new RunnerConnectionRegistry(hubContext, NullLogger<RunnerConnectionRegistry>.Instance, clock);
        var runId = Guid.NewGuid();

        registry.CloseRun(runId);
        Assert.False(await registry.EnqueueAndSendAsync(runId, CreateUserMessage(runId, "while-closed")));

        clock.Advance(RunnerConnectionRegistry.ClosedRunTtl + TimeSpan.FromSeconds(1));

        Assert.True(await registry.EnqueueAndSendAsync(runId, CreateUserMessage(runId, "after-ttl")));
    }

    private static UserMessageCommand CreateUserMessage(Guid runId, string content) =>
        new(Guid.NewGuid(), runId, Guid.NewGuid(), content, DateTimeOffset.UtcNow);

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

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

    private sealed class RecordingHubContext : IHubContext<RunnerHub, IRunnerClient>
    {
        public List<(string ConnectionId, IControlPlaneCommand Command)> SentCommands { get; } = [];
        public bool ThrowOnSend { get; set; }
        public Action<IControlPlaneCommand>? OnSend { get; set; }

        public IHubClients<IRunnerClient> Clients => new RecordingHubClients(this);
        public IGroupManager Groups => throw new NotImplementedException();

        private sealed class RecordingHubClients(RecordingHubContext owner) : IHubClients<IRunnerClient>
        {
            public IRunnerClient Client(string connectionId) => new RecordingRunnerClient(owner, connectionId);
            public IRunnerClient All => throw new NotImplementedException();
            public IRunnerClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
            public IRunnerClient Clients(IReadOnlyList<string> connectionIds) => throw new NotImplementedException();
            public IRunnerClient Group(string groupName) => throw new NotImplementedException();
            public IRunnerClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
            public IRunnerClient Groups(IReadOnlyList<string> groupNames) => throw new NotImplementedException();
            public IRunnerClient User(string userId) => throw new NotImplementedException();
            public IRunnerClient Users(IReadOnlyList<string> userIds) => throw new NotImplementedException();
        }

        private sealed class RecordingRunnerClient(RecordingHubContext owner, string connectionId) : IRunnerClient
        {
            public Task StartTaskAsync(StartTaskCommand command) => RecordAsync(command);
            public Task ReceiveUserMessageAsync(UserMessageCommand command) => RecordAsync(command);
            public Task ReceiveAuthCodeAsync(AuthCodeCommand command) => RecordAsync(command);
            public Task CancelTaskAsync(CancelTaskCommand command) => RecordAsync(command);

            private Task RecordAsync(IControlPlaneCommand command)
            {
                if (owner.ThrowOnSend)
                {
                    throw new IOException("Simulated SignalR send failure.");
                }

                owner.SentCommands.Add((connectionId, command));
                owner.OnSend?.Invoke(command);
                return Task.CompletedTask;
            }
        }
    }
}
