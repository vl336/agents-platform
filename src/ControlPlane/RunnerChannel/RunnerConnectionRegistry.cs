using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

public interface IRunnerCommandDispatcher
{
    string? RegisterConnection(Guid runId, string connectionId, Action abortCallback);

    void UnregisterConnection(Guid runId, string connectionId);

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
/// Coordinates active SignalR runner connections, per-run pending command buffers,
/// FIFO delivery/replay, and closed-run tombstones to prevent lost messages.
/// </summary>
public sealed class RunnerConnectionRegistry : IRunnerCommandDispatcher, IDisposable
{
    internal static readonly TimeSpan ClosedRunTtl = TimeSpan.FromMinutes(10);

    private readonly RunnerConnectionStore _connections = new();
    private readonly RunnerCommandSender _sender;
    private readonly ConcurrentDictionary<Guid, RunCommandQueue> _queues = new();
    private readonly MemoryCache _closedRuns;
    private readonly ILogger<RunnerConnectionRegistry> _logger;

    public RunnerConnectionRegistry(
        IHubContext<RunnerHub, IRunnerClient> hubContext,
        ILogger<RunnerConnectionRegistry> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(hubContext);
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
        _sender = new RunnerCommandSender(hubContext, logger);
        _closedRuns = new MemoryCache(new MemoryCacheOptions
        {
            Clock = new TimeProviderSystemClock(timeProvider ?? TimeProvider.System)
        });
    }

    public string? RegisterConnection(Guid runId, string connectionId, Action abortCallback)
    {
        var superseded = _connections.Register(runId, connectionId, abortCallback);
        if (superseded is null)
        {
            return null;
        }

        _logger.LogWarning(
            "Replacing active SignalR connection {OldConnectionId} with {NewConnectionId} for run {RunId}",
            superseded.ConnectionId,
            connectionId,
            runId);

        try
        {
            superseded.Abort();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to abort superseded connection {OldConnectionId}", superseded.ConnectionId);
        }

        return superseded.ConnectionId;
    }

    public void UnregisterConnection(Guid runId, string connectionId) =>
        _connections.Unregister(runId, connectionId);

    public void AcknowledgeCommand(Guid runId, Guid commandId)
    {
        if (_queues.TryGetValue(runId, out var queue))
        {
            queue.Acknowledge(commandId);
        }
    }

    public void CloseRun(Guid runId, bool abortActiveConnection = false)
    {
        _closedRuns.Set(runId, true, ClosedRunTtl);

        if (_queues.TryRemove(runId, out var queue))
        {
            queue.Clear();
        }

        if (abortActiveConnection && _connections.Remove(runId) is { } active)
        {
            try { active.Abort(); } catch { }
        }
    }

    public async Task<bool> EnqueueAndSendAsync(
        Guid runId,
        IControlPlaneCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (IsRunClosed(runId))
        {
            return false;
        }

        var queue = _queues.GetOrAdd(runId, _ => new RunCommandQueue());
        return await queue.ExecuteSerializedAsync(async () =>
        {
            if (IsRunClosed(runId))
            {
                _queues.TryRemove(KeyValuePair.Create(runId, queue));
                return false;
            }

            queue.Enqueue(command);

            var connectionId = _connections.GetConnectionId(runId);
            if (!string.IsNullOrEmpty(connectionId))
            {
                await _sender.TrySendAsync(connectionId, command).ConfigureAwait(false);
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReplayPendingCommandsAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        if (IsRunClosed(runId) || !_queues.TryGetValue(runId, out var queue))
        {
            return;
        }

        await queue.ExecuteSerializedAsync(async () =>
        {
            if (IsRunClosed(runId))
            {
                return;
            }

            var connectionId = _connections.GetConnectionId(runId);
            var snapshot = queue.Snapshot();
            if (string.IsNullOrEmpty(connectionId) || snapshot.Length == 0)
            {
                return;
            }

            foreach (var command in snapshot)
            {
                if (IsRunClosed(runId))
                {
                    return;
                }

                await _sender.TrySendAsync(connectionId, command).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _closedRuns.Dispose();

    private bool IsRunClosed(Guid runId) => _closedRuns.TryGetValue(runId, out _);

    private sealed class RunCommandQueue
    {
        private readonly Lock _sync = new();
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private readonly List<IControlPlaneCommand> _pending = [];

        public void Enqueue(IControlPlaneCommand command)
        {
            lock (_sync)
            {
                if (!_pending.Any(c => c.CommandId == command.CommandId))
                {
                    _pending.Add(command);
                }
            }
        }

        public void Acknowledge(Guid commandId)
        {
            lock (_sync)
            {
                _pending.RemoveAll(c => c.CommandId == commandId);
            }
        }

        public IControlPlaneCommand[] Snapshot()
        {
            lock (_sync)
            {
                return [.. _pending];
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _pending.Clear();
            }
        }

        public async Task ExecuteSerializedAsync(Func<Task> action, CancellationToken cancellationToken)
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await action().ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        public async Task<T> ExecuteSerializedAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await action().ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }
    }

    private sealed class TimeProviderSystemClock(TimeProvider timeProvider) : ISystemClock
    {
        public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
    }
}
