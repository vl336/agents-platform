using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

public interface IRunnerCommandDispatcher
{
    string? RegisterConnection(Guid runId, string connectionId, Action abortCallback);

    void UnregisterConnection(Guid runId, string connectionId);

    void MarkCancelRequested(Guid runId);

    bool IsCancelRequested(Guid runId);

    bool HasSentStartTask(Guid runId);

    void AcknowledgeCommand(Guid runId, Guid commandId);

    /// <summary>
    /// Marks the run as closed/terminal, clears buffered commands (including any AuthCodeCommand),
    /// and optionally aborts an active connection.
    /// </summary>
    void CloseRun(Guid runId, bool abortActiveConnection = false);

    /// <summary>
    /// Enqueues a command for the given <paramref name="runId"/> and attempts immediate delivery.
    /// Returns <c>false</c> if the run has already been closed/marked terminal so callers can
    /// safely fall back to re-queuing a new Pod.
    /// </summary>
    Task<bool> EnqueueAndSendAsync(
        Guid runId,
        IControlPlaneCommand command,
        CancellationToken cancellationToken = default);

    Task ReplayPendingCommandsAsync(
        Guid runId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Tracks the single active SignalR connection per <c>RunId</c>, serializes outbound command
/// delivery/replay to preserve FIFO order, and tracks closed/terminal runs to prevent lost messages.
/// </summary>
public sealed class RunnerConnectionRegistry(
    IHubContext<RunnerHub, IRunnerClient> hubContext,
    ILogger<RunnerConnectionRegistry> logger,
    TimeProvider? timeProvider = null) : IRunnerCommandDispatcher
{
    private readonly ConcurrentDictionary<Guid, RunConnectionState> _runs = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public string? RegisterConnection(Guid runId, string connectionId, Action abortCallback)
    {
        EvictOldClosedRunsIfNeeded();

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

    /// <summary>
    /// Marks the run as closed/terminal, clears buffered commands (including any AuthCodeCommand),
    /// and optionally aborts an active connection.
    /// </summary>
    public void CloseRun(Guid runId, bool abortActiveConnection = false)
    {
        var state = _runs.GetOrAdd(runId, _ => new RunConnectionState());
        Action? abort = null;

        lock (state.Sync)
        {
            state.Closed = true;
            state.ClosedAt = _timeProvider.GetUtcNow();
            state.PendingCommands.Clear();

            if (abortActiveConnection)
            {
                abort = state.AbortCallback;
                state.ConnectionId = null;
                state.AbortCallback = null;
            }
        }

        if (abort is not null)
        {
            try { abort(); } catch { }
        }

        EvictOldClosedRunsIfNeeded();
    }

    public async Task<bool> EnqueueAndSendAsync(
        Guid runId,
        IControlPlaneCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var state = _runs.GetOrAdd(runId, _ => new RunConnectionState());
        await state.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? connectionId;
            lock (state.Sync)
            {
                if (state.Closed)
                {
                    return false;
                }

                if (!state.PendingCommands.Any(c => c.CommandId == command.CommandId))
                {
                    state.PendingCommands.Add(command);
                }

                if (command is StartTaskCommand)
                {
                    state.StartTaskIssued = true;
                }
                else if (command is CancelTaskCommand)
                {
                    state.CancelRequested = true;
                }

                connectionId = state.ConnectionId;
            }

            if (!string.IsNullOrEmpty(connectionId))
            {
                await TrySendToConnectionAsync(connectionId, command).ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            state.SendLock.Release();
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

        await state.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? connectionId;
            IControlPlaneCommand[] snapshot;
            lock (state.Sync)
            {
                if (state.Closed)
                {
                    return;
                }

                connectionId = state.ConnectionId;
                snapshot = [.. state.PendingCommands];
            }

            if (string.IsNullOrEmpty(connectionId) || snapshot.Length == 0)
            {
                return;
            }

            foreach (var command in snapshot)
            {
                await TrySendToConnectionAsync(connectionId, command).ConfigureAwait(false);
            }
        }
        finally
        {
            state.SendLock.Release();
        }
    }

    private void EvictOldClosedRunsIfNeeded()
    {
        if (_runs.Count < 256)
        {
            return;
        }

        var cutoff = _timeProvider.GetUtcNow().AddMinutes(-10);
        foreach (var (runId, state) in _runs)
        {
            var canEvict = false;
            lock (state.Sync)
            {
                canEvict = state.Closed && state.ClosedAt.HasValue && state.ClosedAt.Value < cutoff;
            }

            if (canEvict)
            {
                _runs.TryRemove(runId, out _);
            }
        }
    }

    private async Task TrySendToConnectionAsync(
        string connectionId,
        IControlPlaneCommand command)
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
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public string? ConnectionId { get; set; }
        public Action? AbortCallback { get; set; }
        public bool CancelRequested { get; set; }
        public bool StartTaskIssued { get; set; }
        public bool Closed { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public List<IControlPlaneCommand> PendingCommands { get; } = [];
    }
}
