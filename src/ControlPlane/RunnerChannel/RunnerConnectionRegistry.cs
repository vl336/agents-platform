using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

public interface IRunnerCommandDispatcher
{
    Task EnqueueAndSendAsync(
        Guid runId,
        IControlPlaneCommand command,
        CancellationToken cancellationToken = default);

    Task ReplayPendingCommandsAsync(
        Guid runId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Tracks the single active SignalR connection per <c>RunId</c>, stores unacknowledged
/// commands for replay on reconnect, and tracks cancel-requested state for heartbeat acks.
/// </summary>
public sealed class RunnerConnectionRegistry(
    IHubContext<RunnerHub, IRunnerClient> hubContext,
    ILogger<RunnerConnectionRegistry> logger) : IRunnerCommandDispatcher
{
    private readonly ConcurrentDictionary<Guid, RunConnectionState> _runs = new();

    public string? RegisterConnection(Guid runId, string connectionId, Action abortCallback)
    {
        var state = _runs.GetOrAdd(runId, _ => new RunConnectionState());
        Action? previousAbort = null;
        string? previousConnectionId = null;

        lock (state.Sync)
        {
            if (!string.IsNullOrEmpty(state.ConnectionId) &&
                !string.Equals(state.ConnectionId, connectionId, StringComparison.Ordinal))
            {
                previousConnectionId = state.ConnectionId;
                previousAbort = state.AbortCallback;
            }

            state.ConnectionId = connectionId;
            state.AbortCallback = abortCallback;
        }

        if (previousAbort is not null)
        {
            logger.LogWarning(
                "Replacing active SignalR connection {OldConnectionId} with {NewConnectionId} for run {RunId}",
                previousConnectionId,
                connectionId,
                runId);
            try
            {
                previousAbort();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to abort superseded connection {OldConnectionId}", previousConnectionId);
            }
        }

        return previousConnectionId;
    }

    public void UnregisterConnection(Guid runId, string connectionId)
    {
        if (!_runs.TryGetValue(runId, out var state))
        {
            return;
        }

        lock (state.Sync)
        {
            if (string.Equals(state.ConnectionId, connectionId, StringComparison.Ordinal))
            {
                state.ConnectionId = null;
                state.AbortCallback = null;
            }
        }
    }

    public void MarkCancelRequested(Guid runId)
    {
        var state = _runs.GetOrAdd(runId, _ => new RunConnectionState());
        lock (state.Sync)
        {
            state.CancelRequested = true;
        }
    }

    public bool IsCancelRequested(Guid runId)
    {
        if (!_runs.TryGetValue(runId, out var state))
        {
            return false;
        }

        lock (state.Sync)
        {
            return state.CancelRequested;
        }
    }

    public bool HasSentStartTask(Guid runId)
    {
        if (!_runs.TryGetValue(runId, out var state))
        {
            return false;
        }

        lock (state.Sync)
        {
            return state.StartTaskIssued;
        }
    }

    public void MarkStartTaskIssued(Guid runId)
    {
        var state = _runs.GetOrAdd(runId, _ => new RunConnectionState());
        lock (state.Sync)
        {
            state.StartTaskIssued = true;
        }
    }

    public void AcknowledgeCommand(Guid runId, Guid commandId)
    {
        if (!_runs.TryGetValue(runId, out var state))
        {
            return;
        }

        lock (state.Sync)
        {
            state.PendingCommands.RemoveAll(c => c.CommandId == commandId);
        }
    }

    public void ClearRun(Guid runId)
    {
        _runs.TryRemove(runId, out _);
    }

    public async Task EnqueueAndSendAsync(
        Guid runId,
        IControlPlaneCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var state = _runs.GetOrAdd(runId, _ => new RunConnectionState());
        string? connectionId;

        lock (state.Sync)
        {
            if (!state.PendingCommands.Any(c => c.CommandId == command.CommandId))
            {
                state.PendingCommands.Add(command);
            }

            if (command is CancelTaskCommand)
            {
                state.CancelRequested = true;
            }

            connectionId = state.ConnectionId;
        }

        if (!string.IsNullOrEmpty(connectionId))
        {
            await TrySendToConnectionAsync(connectionId, command, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ReplayPendingCommandsAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        if (!_runs.TryGetValue(runId, out var state))
        {
            return;
        }

        string? connectionId;
        IControlPlaneCommand[] snapshot;
        lock (state.Sync)
        {
            connectionId = state.ConnectionId;
            snapshot = [.. state.PendingCommands];
        }

        if (string.IsNullOrEmpty(connectionId) || snapshot.Length == 0)
        {
            return;
        }

        foreach (var command in snapshot)
        {
            await TrySendToConnectionAsync(connectionId, command, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TrySendToConnectionAsync(
        string connectionId,
        IControlPlaneCommand command,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = hubContext.Clients.Client(connectionId);
            switch (command)
            {
                case StartTaskCommand start:
                    await client.StartTaskAsync(start).ConfigureAwait(false);
                    break;
                case UserMessageCommand msg:
                    await client.ReceiveUserMessageAsync(msg).ConfigureAwait(false);
                    break;
                case UserInputResponseCommand resp:
                    await client.ReceiveUserInputResponseAsync(resp).ConfigureAwait(false);
                    break;
                case AuthCodeCommand auth:
                    // Never log auth.Code.
                    await client.ReceiveAuthCodeAsync(auth).ConfigureAwait(false);
                    break;
                case CancelTaskCommand cancel:
                    await client.CancelTaskAsync(cancel).ConfigureAwait(false);
                    break;
                default:
                    logger.LogWarning("Unsupported command type {CommandType}", command.GetType().Name);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Command stays in PendingCommands and will be replayed on reconnect.
            logger.LogWarning(
                ex,
                "Failed to deliver {CommandType} ({CommandId}) to connection {ConnectionId}; will replay on reconnect.",
                command.GetType().Name,
                command.CommandId,
                connectionId);
        }
    }

    private sealed class RunConnectionState
    {
        public object Sync { get; } = new();
        public string? ConnectionId { get; set; }
        public Action? AbortCallback { get; set; }
        public bool CancelRequested { get; set; }
        public bool StartTaskIssued { get; set; }
        public List<IControlPlaneCommand> PendingCommands { get; } = [];
    }
}
