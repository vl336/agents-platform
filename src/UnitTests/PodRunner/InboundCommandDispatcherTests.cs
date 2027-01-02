using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Client;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class InboundCommandDispatcherTests
{
    private static readonly Guid RunId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void Constructor_InvalidArguments_Throws()
    {
        Assert.Throws<ArgumentException>(() => new InboundCommandDispatcher(Guid.Empty, NullLogger.Instance, _ => Task.CompletedTask));
        Assert.Throws<ArgumentNullException>(() => new InboundCommandDispatcher(RunId, null!, _ => Task.CompletedTask));
        Assert.Throws<ArgumentNullException>(() => new InboundCommandDispatcher(RunId, NullLogger.Instance, null!));
    }

    [Fact]
    public async Task DispatchAsync_ValidCommand_WritesToChannelAndSendsAcceptedAck()
    {
        var acks = new List<CommandAck>();
        using var dispatcher = new InboundCommandDispatcher(RunId, NullLogger.Instance, ack =>
        {
            acks.Add(ack);
            return Task.CompletedTask;
        });

        var cmd = new UserMessageCommand(Guid.NewGuid(), RunId, Guid.NewGuid(), "hello", DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync(cmd);

        Assert.True(dispatcher.Commands.TryRead(out var received));
        Assert.Equal(cmd, received);

        var ack = Assert.Single(acks);
        Assert.Equal(cmd.CommandId, ack.CommandId);
        Assert.Equal(RunId, ack.RunId);
        Assert.True(ack.Accepted);
        Assert.False(ack.Duplicate);
        Assert.Null(ack.ErrorMessage);
    }

    [Fact]
    public async Task DispatchAsync_MismatchedRunId_RejectsWithoutEnqueueingOrCancelling()
    {
        var acks = new List<CommandAck>();
        using var dispatcher = new InboundCommandDispatcher(RunId, NullLogger.Instance, ack =>
        {
            acks.Add(ack);
            return Task.CompletedTask;
        });

        var wrongRunId = Guid.NewGuid();
        var cmd = new CancelTaskCommand(Guid.NewGuid(), wrongRunId, "wrong run", DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync(cmd);

        Assert.False(dispatcher.Commands.TryRead(out _));
        Assert.False(dispatcher.CancellationRequestedToken.IsCancellationRequested);
        Assert.Null(dispatcher.CancellationReason);

        var ack = Assert.Single(acks);
        Assert.Equal(cmd.CommandId, ack.CommandId);
        Assert.Equal(RunId, ack.RunId);
        Assert.False(ack.Accepted);
        Assert.False(ack.Duplicate);
        Assert.Equal("RunId mismatch.", ack.ErrorMessage);
    }

    [Fact]
    public async Task DispatchAsync_DuplicateCommandId_IgnoresSecondDeliveryAndSendsDuplicateAck()
    {
        var acks = new List<CommandAck>();
        using var dispatcher = new InboundCommandDispatcher(RunId, NullLogger.Instance, ack =>
        {
            acks.Add(ack);
            return Task.CompletedTask;
        });

        var cmd = new UserMessageCommand(Guid.NewGuid(), RunId, Guid.NewGuid(), "hello", DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync(cmd);
        await dispatcher.DispatchAsync(cmd);

        Assert.True(dispatcher.Commands.TryRead(out var first));
        Assert.Equal(cmd, first);
        Assert.False(dispatcher.Commands.TryRead(out _));

        Assert.Equal(2, acks.Count);
        Assert.True(acks[0].Accepted);
        Assert.False(acks[0].Duplicate);
        Assert.True(acks[1].Accepted);
        Assert.True(acks[1].Duplicate);
    }

    [Fact]
    public async Task DispatchAsync_CancelTaskCommand_WritesCommandBeforeCancellingTokenAndStoresFirstReason()
    {
        var acks = new List<CommandAck>();
        using var dispatcher = new InboundCommandDispatcher(RunId, NullLogger.Instance, ack =>
        {
            acks.Add(ack);
            return Task.CompletedTask;
        });

        var commandVisibleWhenTokenCancelled = false;
        using var registration = dispatcher.CancellationRequestedToken.Register(() =>
        {
            commandVisibleWhenTokenCancelled = dispatcher.Commands.TryPeek(out var peeked) && peeked is CancelTaskCommand;
        });

        var cancel1 = new CancelTaskCommand(Guid.NewGuid(), RunId, "User clicked cancel", DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync(cancel1);

        Assert.True(dispatcher.CancellationRequestedToken.IsCancellationRequested);
        Assert.True(commandVisibleWhenTokenCancelled);
        Assert.Equal("User clicked cancel", dispatcher.CancellationReason);
        Assert.True(dispatcher.Commands.TryRead(out var received));
        Assert.Equal(cancel1, received);

        // Second distinct CancelTaskCommand must not overwrite the initial CancellationReason
        var cancel2 = new CancelTaskCommand(Guid.NewGuid(), RunId, "Timeout", DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync(cancel2);
        Assert.Equal("User clicked cancel", dispatcher.CancellationReason);
    }

    [Fact]
    public async Task DispatchAsync_AuthCodeCommand_NeverLogsSecretCode()
    {
        var logger = new CapturingLogger();
        using var dispatcher = new InboundCommandDispatcher(RunId, logger, _ => Task.CompletedTask);

        const string secretCode = "TOP-SECRET-AUTH-CODE-987654";
        var requestId = Guid.NewGuid();
        var cmd = new AuthCodeCommand(Guid.NewGuid(), RunId, requestId, secretCode, DateTimeOffset.UtcNow);

        await dispatcher.DispatchAsync(cmd);

        Assert.True(dispatcher.Commands.TryRead(out var received));
        Assert.Equal(cmd, received);
        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(secretCode, StringComparison.Ordinal));
        Assert.Contains(logger.Messages, m => m.Contains(requestId.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void SignalCancelRequested_IsIdempotentAndSafeAfterDispose()
    {
        var dispatcher = new InboundCommandDispatcher(RunId, NullLogger.Instance, _ => Task.CompletedTask);

        Assert.False(dispatcher.CancellationRequestedToken.IsCancellationRequested);
        dispatcher.SignalCancelRequested();
        Assert.True(dispatcher.CancellationRequestedToken.IsCancellationRequested);

        // Calling again and after Dispose must not throw
        dispatcher.SignalCancelRequested();
        dispatcher.Dispose();
        dispatcher.Dispose();
        dispatcher.SignalCancelRequested();

        Assert.True(dispatcher.Commands.Completion.IsCompleted);
    }

    [Fact]
    public async Task DispatchAsync_AfterDispose_DoesNotEnqueueOrSendAck()
    {
        var acks = new List<CommandAck>();
        var dispatcher = new InboundCommandDispatcher(RunId, NullLogger.Instance, ack =>
        {
            acks.Add(ack);
            return Task.CompletedTask;
        });

        dispatcher.Dispose();

        var cmd = new UserMessageCommand(Guid.NewGuid(), RunId, Guid.NewGuid(), "after-dispose", DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync(cmd);

        Assert.Empty(acks);
        Assert.False(dispatcher.Commands.TryRead(out _));
    }

    [Fact]
    public async Task DispatchAsync_ConcurrentDuplicates_EnqueueOnceAndAckDuplicates()
    {
        var acks = new ConcurrentBag<CommandAck>();
        using var dispatcher = new InboundCommandDispatcher(RunId, NullLogger.Instance, ack =>
        {
            acks.Add(ack);
            return Task.CompletedTask;
        });

        var cmd = new UserMessageCommand(Guid.NewGuid(), RunId, Guid.NewGuid(), "race", DateTimeOffset.UtcNow);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => dispatcher.DispatchAsync(cmd))));

        Assert.True(dispatcher.Commands.TryRead(out var received));
        Assert.Equal(cmd, received);
        Assert.False(dispatcher.Commands.TryRead(out _));

        Assert.Equal(16, acks.Count);
        Assert.Single(acks, a => a.Accepted && !a.Duplicate);
        Assert.Equal(15, acks.Count(a => a.Accepted && a.Duplicate));
    }

    private sealed class CapturingLogger : ILogger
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
