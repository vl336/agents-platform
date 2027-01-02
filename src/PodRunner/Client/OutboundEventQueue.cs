using Shared.Protocol;

namespace PodRunner.Client;

internal sealed record PendingEvent(IRunnerEvent Event, TaskCompletionSource<EventAck>? AckTcs);

internal sealed class OutboundEventQueue
{
    private readonly Guid _runId;
    private readonly int _maxPendingEvents;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _outboundLock = new();
    private readonly LinkedList<PendingEvent> _pendingEvents = new();

    private long _nextSequence;
    private long _lastCommittedSequence;
    private int _droppedLogCount;
    private bool _exited;
    private Exception? _fatalError;
    private bool _terminalSent;

    public OutboundEventQueue(Guid runId, int maxPendingEvents, TimeProvider? timeProvider = null)
    {
        if (runId == Guid.Empty)
        {
            throw new ArgumentException("RunId must not be empty.", nameof(runId));
        }

        if (maxPendingEvents < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingEvents), "MaxPendingEvents must be at least 1.");
        }

        _runId = runId;
        _maxPendingEvents = maxPendingEvents;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public long NextSequence
    {
        get
        {
            lock (_outboundLock)
            {
                return _nextSequence;
            }
        }
    }

    public long LastCommittedSequence
    {
        get
        {
            lock (_outboundLock)
            {
                return _lastCommittedSequence;
            }
        }
    }

    public bool HasUncommitted
    {
        get
        {
            lock (_outboundLock)
            {
                return _pendingEvents.Count > 0 || _droppedLogCount > 0;
            }
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_outboundLock)
            {
                return _pendingEvents.Count;
            }
        }
    }

    public int DroppedLogCount
    {
        get
        {
            lock (_outboundLock)
            {
                return _droppedLogCount;
            }
        }
    }

    public bool IsTerminalSent => Volatile.Read(ref _terminalSent);

    public bool Enqueue(
        Func<long, IRunnerEvent> eventFactory,
        TaskCompletionSource<EventAck>? ackTcs = null,
        bool isTerminal = false)
    {
        ArgumentNullException.ThrowIfNull(eventFactory);

        Exception? alreadyExitedError = null;
        var alreadyExited = false;
        long committedSeq = 0;
        var terminalSent = false;

        lock (_outboundLock)
        {
            if (isTerminal)
            {
                Volatile.Write(ref _terminalSent, true);
            }

            if (_exited)
            {
                alreadyExited = true;
                alreadyExitedError = _fatalError;
                committedSeq = _lastCommittedSequence;
                terminalSent = _terminalSent;
            }
            else
            {
                FlushDroppedLogsMarkerUnsafe();
                var seq = ++_nextSequence;
                var evt = eventFactory(seq);
                _pendingEvents.AddLast(new PendingEvent(evt, ackTcs));
            }
        }

        if (alreadyExited)
        {
            if (ackTcs is not null)
            {
                if (alreadyExitedError is not null)
                {
                    ackTcs.TrySetException(alreadyExitedError);
                }
                else if (terminalSent)
                {
                    ackTcs.TrySetResult(new EventAck(Guid.Empty, committedSeq, Accepted: true, Duplicate: false, committedSeq));
                }
                else
                {
                    ackTcs.TrySetException(new InvalidOperationException("Runner channel is not active."));
                }
            }

            return false;
        }

        return true;
    }

    public bool EnqueueLog(RunLogLevel level, RunLogSource source, string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var chunks = LogChunker.Split(text, ProtocolConstants.MaxLogChunkBytes);
        var enqueuedAny = false;

        lock (_outboundLock)
        {
            if (_exited)
            {
                return false;
            }

            foreach (var chunk in chunks)
            {
                // ADR-002 §5: drop RunLogEvent BEFORE assigning Sequence on buffer overflow.
                // Reserve one slot if a truncation marker needs to be emitted first.
                var requiredSlots = _droppedLogCount > 0 ? 2 : 1;
                if (_pendingEvents.Count + requiredSlots > _maxPendingEvents)
                {
                    _droppedLogCount++;
                    continue;
                }

                FlushDroppedLogsMarkerUnsafe();

                var seq = ++_nextSequence;
                var evt = new RunLogEvent(
                    EventId: Guid.NewGuid(),
                    RunId: _runId,
                    Sequence: seq,
                    Timestamp: _timeProvider.GetUtcNow(),
                    Level: level,
                    Source: source,
                    Text: chunk);

                _pendingEvents.AddLast(new PendingEvent(evt, null));
                enqueuedAny = true;
            }
        }

        return enqueuedAny;
    }

    public PendingEvent? TryPeekNext()
    {
        lock (_outboundLock)
        {
            if (_exited)
            {
                return null;
            }

            if (_pendingEvents.Count == 0 && _droppedLogCount > 0)
            {
                FlushDroppedLogsMarkerUnsafe();
            }

            return _pendingEvents.First?.Value;
        }
    }

    public void RemoveCommittedUpTo(long sequence, EventAck ack)
    {
        ArgumentNullException.ThrowIfNull(ack);

        List<TaskCompletionSource<EventAck>>? toComplete = null;

        lock (_outboundLock)
        {
            if (sequence > _lastCommittedSequence)
            {
                _lastCommittedSequence = sequence;
            }

            while (_pendingEvents.First is not null && _pendingEvents.First.Value.Event.Sequence <= sequence)
            {
                var item = _pendingEvents.First.Value;
                _pendingEvents.RemoveFirst();
                if (item.AckTcs is not null)
                {
                    toComplete ??= [];
                    toComplete.Add(item.AckTcs);
                }
            }
        }

        if (toComplete is not null)
        {
            foreach (var tcs in toComplete)
            {
                tcs.TrySetResult(ack);
            }
        }
    }

    public bool TryRewindForSequenceGap(EventAck ack, out long? earliestBufferedSequence)
    {
        ArgumentNullException.ThrowIfNull(ack);

        List<TaskCompletionSource<EventAck>>? toComplete = null;

        lock (_outboundLock)
        {
            if (ack.LastCommittedSequence > _lastCommittedSequence)
            {
                _lastCommittedSequence = ack.LastCommittedSequence;
            }

            while (_pendingEvents.First is not null && _pendingEvents.First.Value.Event.Sequence <= ack.LastCommittedSequence)
            {
                var item = _pendingEvents.First.Value;
                _pendingEvents.RemoveFirst();
                if (item.AckTcs is not null)
                {
                    toComplete ??= [];
                    toComplete.Add(item.AckTcs);
                }
            }

            earliestBufferedSequence = _pendingEvents.First?.Value.Event.Sequence;
        }

        if (toComplete is not null)
        {
            foreach (var tcs in toComplete)
            {
                tcs.TrySetResult(ack);
            }
        }

        return earliestBufferedSequence is not null && earliestBufferedSequence.Value <= ack.LastCommittedSequence + 1;
    }

    public void ReconcileCommittedSequence(long lastCommittedSequence)
    {
        if (lastCommittedSequence <= LastCommittedSequence)
        {
            return;
        }

        var syntheticAck = new EventAck(
            Guid.Empty,
            lastCommittedSequence,
            Accepted: true,
            Duplicate: false,
            lastCommittedSequence);
        RemoveCommittedUpTo(lastCommittedSequence, syntheticAck);
    }

    public void CompleteAllPendingWithAccepted(long lastSequence)
    {
        var syntheticAck = new EventAck(Guid.Empty, lastSequence, Accepted: true, Duplicate: false, lastSequence);
        List<TaskCompletionSource<EventAck>>? toComplete = null;

        lock (_outboundLock)
        {
            _droppedLogCount = 0;

            if (lastSequence > _lastCommittedSequence)
            {
                _lastCommittedSequence = lastSequence;
            }

            while (_pendingEvents.First is not null)
            {
                var item = _pendingEvents.First.Value;
                _pendingEvents.RemoveFirst();
                if (item.AckTcs is not null)
                {
                    toComplete ??= [];
                    toComplete.Add(item.AckTcs);
                }
            }
        }

        if (toComplete is not null)
        {
            foreach (var tcs in toComplete)
            {
                tcs.TrySetResult(syntheticAck);
            }
        }
    }

    public void FailSinglePendingAndResequence(PendingEvent sent, long lastCommittedSequence, Exception ex)
    {
        ArgumentNullException.ThrowIfNull(sent);
        ArgumentNullException.ThrowIfNull(ex);

        lock (_outboundLock)
        {
            if (lastCommittedSequence > _lastCommittedSequence)
            {
                _lastCommittedSequence = lastCommittedSequence;
            }

            var node = _pendingEvents.First;
            while (node is not null)
            {
                if (ReferenceEquals(node.Value, sent))
                {
                    _pendingEvents.Remove(node);
                    break;
                }

                node = node.Next;
            }

            // Re-sequence remaining buffered events contiguously after _lastCommittedSequence
            // so a single non-fatal rejection (e.g. InvalidTransition / PayloadTooLarge) does not
            // cause a permanent SequenceGap on subsequent events.
            var nextSeq = _lastCommittedSequence;
            for (var current = _pendingEvents.First; current is not null; current = current.Next)
            {
                nextSeq++;
                if (current.Value.Event.Sequence != nextSeq)
                {
                    current.Value = current.Value with { Event = WithSequence(current.Value.Event, nextSeq) };
                }
            }

            _nextSequence = nextSeq;
        }

        sent.AckTcs?.TrySetException(ex);
    }

    public void FailAllPending(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        List<TaskCompletionSource<EventAck>>? toFail = null;

        lock (_outboundLock)
        {
            _fatalError ??= ex;
            _droppedLogCount = 0;
            while (_pendingEvents.First is not null)
            {
                var item = _pendingEvents.First.Value;
                _pendingEvents.RemoveFirst();
                if (item.AckTcs is not null)
                {
                    toFail ??= [];
                    toFail.Add(item.AckTcs);
                }
            }
        }

        if (toFail is not null)
        {
            foreach (var tcs in toFail)
            {
                tcs.TrySetException(ex);
            }
        }
    }

    public void MarkExited()
    {
        List<TaskCompletionSource<EventAck>>? remaining = null;
        Exception? fatal;
        long lastCommitted;
        bool terminalSent;

        lock (_outboundLock)
        {
            _exited = true;
            _droppedLogCount = 0;
            fatal = _fatalError;
            lastCommitted = _lastCommittedSequence;
            terminalSent = _terminalSent;

            while (_pendingEvents.First is not null)
            {
                var item = _pendingEvents.First.Value;
                _pendingEvents.RemoveFirst();
                if (item.AckTcs is not null)
                {
                    remaining ??= [];
                    remaining.Add(item.AckTcs);
                }
            }
        }

        if (remaining is not null)
        {
            var exitEx = fatal ?? new OperationCanceledException("Runner channel stopped before event was acknowledged.");
            var syntheticAck = new EventAck(Guid.Empty, lastCommitted, Accepted: true, Duplicate: false, lastCommitted);

            foreach (var tcs in remaining)
            {
                if (fatal is null && terminalSent)
                {
                    tcs.TrySetResult(syntheticAck);
                }
                else
                {
                    tcs.TrySetException(exitEx);
                }
            }
        }
    }

    private void FlushDroppedLogsMarkerUnsafe()
    {
        if (_droppedLogCount <= 0)
        {
            return;
        }

        var dropped = _droppedLogCount;
        _droppedLogCount = 0;

        var seq = ++_nextSequence;
        var marker = new RunLogEvent(
            EventId: Guid.NewGuid(),
            RunId: _runId,
            Sequence: seq,
            Timestamp: _timeProvider.GetUtcNow(),
            Level: RunLogLevel.Warning,
            Source: RunLogSource.Runner,
            Text: $"[truncated {dropped} log chunk(s) due to outbound buffer overflow]");

        _pendingEvents.AddLast(new PendingEvent(marker, null));
    }

    private static IRunnerEvent WithSequence(IRunnerEvent evt, long sequence) => evt switch
    {
        PodReadyEvent e => e with { Sequence = sequence },
        RunStatusChangedEvent e => e with { Sequence = sequence },
        RunLogEvent e => e with { Sequence = sequence },
        AgentMessageEvent e => e with { Sequence = sequence },
        AuthRequiredEvent e => e with { Sequence = sequence },
        HarnessSessionUpdatedEvent e => e with { Sequence = sequence },
        RunCompletedEvent e => e with { Sequence = sequence },
        _ => throw new NotSupportedException($"Unsupported runner event type: {evt.GetType().Name}")
    };
}
