using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace PodRunner.Client;

internal sealed class InboundCommandDispatcher : IDisposable
{
    private readonly Guid _runId;
    private readonly ILogger _logger;
    private readonly Func<CommandAck, Task> _ackSender;

    private readonly Channel<IControlPlaneCommand> _commandsChannel =
        Channel.CreateUnbounded<IControlPlaneCommand>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false
        });

    private readonly ConcurrentDictionary<Guid, byte> _processedCommandIds = new();
    private readonly CancellationTokenSource _cancelRequestedCts = new();

    private string? _cancellationReason;
    private int _disposed;

    public InboundCommandDispatcher(
        Guid runId,
        ILogger logger,
        Func<CommandAck, Task> ackSender)
    {
        if (runId == Guid.Empty)
        {
            throw new ArgumentException("RunId must not be empty.", nameof(runId));
        }

        _runId = runId;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ackSender = ackSender ?? throw new ArgumentNullException(nameof(ackSender));
    }

    public ChannelReader<IControlPlaneCommand> Commands => _commandsChannel.Reader;

    public CancellationToken CancellationRequestedToken => _cancelRequestedCts.Token;

    public string? CancellationReason => Volatile.Read(ref _cancellationReason);

    public async Task DispatchAsync(IControlPlaneCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (command.RunId != _runId)
        {
            _logger.LogWarning(
                "Ignoring command {CommandId} with mismatched RunId {CommandRunId} (expected {ExpectedRunId})",
                command.CommandId,
                command.RunId,
                _runId);

            await _ackSender(new CommandAck(
                command.CommandId,
                _runId,
                Accepted: false,
                Duplicate: false,
                ErrorMessage: "RunId mismatch.")).ConfigureAwait(false);
            return;
        }

        var isNew = _processedCommandIds.TryAdd(command.CommandId, 0);
        if (!isNew)
        {
            _logger.LogDebug(
                "Duplicate command {CommandType} ({CommandId}) ignored; sending duplicate ack",
                command.GetType().Name,
                command.CommandId);

            await _ackSender(new CommandAck(
                command.CommandId,
                _runId,
                Accepted: true,
                Duplicate: true)).ConfigureAwait(false);
            return;
        }

        // ADR-002 §2: never log AuthCodeCommand.Code
        if (command is AuthCodeCommand authCmd)
        {
            _logger.LogInformation(
                "Received AuthCodeCommand {CommandId} for request {RequestId}",
                authCmd.CommandId,
                authCmd.RequestId);
        }
        else
        {
            _logger.LogInformation(
                "Received command {CommandType} ({CommandId}) for run {RunId}",
                command.GetType().Name,
                command.CommandId,
                _runId);
        }

        if (command is CancelTaskCommand cancelCmd)
        {
            Interlocked.CompareExchange(ref _cancellationReason, cancelCmd.Reason, null);
        }

        // Write to channel BEFORE cancelling token so readers observe the command without racing.
        if (!_commandsChannel.Writer.TryWrite(command))
        {
            // Channel was already completed concurrently via Dispose(); do not ack a dropped command.
            return;
        }

        if (command is CancelTaskCommand)
        {
            SignalCancelRequested();
        }

        await _ackSender(new CommandAck(
            command.CommandId,
            _runId,
            Accepted: true,
            Duplicate: false)).ConfigureAwait(false);
    }

    public void SignalCancelRequested()
    {
        try
        {
            if (!_cancelRequestedCts.IsCancellationRequested)
            {
                _cancelRequestedCts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _commandsChannel.Writer.TryComplete();
        _cancelRequestedCts.Dispose();
    }
}
