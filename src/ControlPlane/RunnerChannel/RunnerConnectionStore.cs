namespace ControlPlane.RunnerChannel;

internal sealed record ActiveRunnerConnection(string ConnectionId, Action Abort);

/// <summary>
/// Tracks the single active SignalR connection per <c>RunId</c>.
/// </summary>
internal sealed class RunnerConnectionStore
{
    private readonly Lock _sync = new();
    private readonly Dictionary<Guid, ActiveRunnerConnection> _connections = [];

    /// <summary>
    /// Registers a new active connection for <paramref name="runId"/> and returns the superseded
    /// connection (if any) so the caller can abort it outside the lock.
    /// </summary>
    public ActiveRunnerConnection? Register(Guid runId, string connectionId, Action abortCallback)
    {
        ActiveRunnerConnection? superseded = null;

        lock (_sync)
        {
            if (_connections.TryGetValue(runId, out var existing) &&
                !string.Equals(existing.ConnectionId, connectionId, StringComparison.Ordinal))
            {
                superseded = existing;
            }

            _connections[runId] = new ActiveRunnerConnection(connectionId, abortCallback);
        }

        return superseded;
    }

    public void Unregister(Guid runId, string connectionId)
    {
        lock (_sync)
        {
            if (_connections.TryGetValue(runId, out var existing) &&
                string.Equals(existing.ConnectionId, connectionId, StringComparison.Ordinal))
            {
                _connections.Remove(runId);
            }
        }
    }

    public string? GetConnectionId(Guid runId)
    {
        lock (_sync)
        {
            return _connections.TryGetValue(runId, out var existing) ? existing.ConnectionId : null;
        }
    }

    public ActiveRunnerConnection? Remove(Guid runId)
    {
        lock (_sync)
        {
            return _connections.Remove(runId, out var existing) ? existing : null;
        }
    }
}
