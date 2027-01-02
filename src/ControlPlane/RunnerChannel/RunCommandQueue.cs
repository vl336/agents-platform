using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

/// <summary>
/// Per-run pending command buffer with serialized FIFO delivery gating and atomic close/clear.
/// </summary>
internal sealed class RunCommandQueue
{
    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly List<IControlPlaneCommand> _pending = [];
    private bool _closed;

    public bool TryEnqueue(IControlPlaneCommand command)
    {
        lock (_sync)
        {
            if (_closed)
            {
                return false;
            }

            if (!_pending.Any(c => c.CommandId == command.CommandId))
            {
                _pending.Add(command);
            }

            return true;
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
            return _closed ? [] : [.. _pending];
        }
    }

    public void CloseAndClear()
    {
        lock (_sync)
        {
            _closed = true;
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
