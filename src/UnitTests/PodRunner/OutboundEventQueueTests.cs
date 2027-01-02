using PodRunner.Client;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class OutboundEventQueueTests
{
    private static readonly Guid RunId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void Constructor_InvalidArguments_Throws()
    {
        Assert.Throws<ArgumentException>(() => new OutboundEventQueue(Guid.Empty, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutboundEventQueue(RunId, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutboundEventQueue(RunId, -5));
    }

    [Fact]
    public void Enqueue_AssignsContiguousMonotonicSequences()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);

        Assert.True(queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.VerifyingProxy)));
        Assert.True(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Runner, "hello"));
        Assert.True(queue.Enqueue(seq => CreateAgentMessage(seq, "hi")));

        Assert.Equal(3, queue.NextSequence);
        Assert.Equal(3, queue.PendingCount);
        Assert.True(queue.HasUncommitted);

        var seen = DrainAllByCommit(queue);
        Assert.Equal([1L, 2L, 3L], seen.Select(e => e.Sequence).ToArray());
        Assert.IsType<RunStatusChangedEvent>(seen[0]);
        Assert.IsType<RunLogEvent>(seen[1]);
        Assert.IsType<AgentMessageEvent>(seen[2]);
        Assert.False(queue.HasUncommitted);
    }

    [Fact]
    public void EnqueueLog_SplitsOversizedTextIntoMultipleChunksWithContiguousSequences()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        var largeText = new string('x', ProtocolConstants.MaxLogChunkBytes + 100);

        var enqueued = queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, largeText);

        Assert.True(enqueued);
        Assert.Equal(2, queue.PendingCount);
        Assert.Equal(2, queue.NextSequence);

        var events = DrainAllByCommit(queue).Cast<RunLogEvent>().ToArray();
        Assert.Equal([1L, 2L], events.Select(e => e.Sequence).ToArray());
        Assert.Equal(largeText, string.Concat(events.Select(e => e.Text)));
    }

    [Fact]
    public void EnqueueLog_OnBufferOverflow_DropsBeforeSequenceAndEmitsTruncationMarkerBeforeNextEvent()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 2);

        // Fill buffer to capacity (2 events: seq 1, 2)
        Assert.True(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "log-1"));
        Assert.True(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "log-2"));

        // Overflow: dropped BEFORE assigning sequence
        Assert.False(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-1"));
        Assert.False(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-2"));
        Assert.False(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-3"));

        Assert.Equal(2, queue.NextSequence);
        Assert.Equal(2, queue.PendingCount);
        Assert.Equal(3, queue.DroppedLogCount);

        // Non-log event bypasses log cap and flushes truncation marker first (seq 3 = marker, seq 4 = agent message)
        Assert.True(queue.Enqueue(seq => CreateAgentMessage(seq, "final")));
        Assert.Equal(0, queue.DroppedLogCount);
        Assert.Equal(4, queue.NextSequence);

        var events = DrainAllByCommit(queue);
        Assert.Equal([1L, 2L, 3L, 4L], events.Select(e => e.Sequence).ToArray());

        var marker = Assert.IsType<RunLogEvent>(events[2]);
        Assert.Equal(RunLogLevel.Warning, marker.Level);
        Assert.Equal(RunLogSource.Runner, marker.Source);
        Assert.Equal("[truncated 3 log chunk(s) due to outbound buffer overflow]", marker.Text);
        Assert.IsType<AgentMessageEvent>(events[3]);
    }

    [Fact]
    public void EnqueueLog_AfterDrops_ReservesTwoSlotsForMarkerAndLogChunk()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 2);

        Assert.True(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "log-1"));
        Assert.True(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "log-2"));
        Assert.False(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-1"));

        // Commit only 1 event -> 1 slot free, but 2 slots required (marker + new log) -> still dropped
        queue.RemoveCommittedUpTo(1, AcceptedAck(1));
        Assert.Equal(1, queue.PendingCount);
        Assert.False(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-2"));
        Assert.Equal(2, queue.DroppedLogCount);

        // Commit second event -> 2 slots free -> marker + new log both fit
        queue.RemoveCommittedUpTo(2, AcceptedAck(2));
        Assert.Equal(0, queue.PendingCount);
        Assert.True(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "log-after-drain"));
        Assert.Equal(0, queue.DroppedLogCount);

        var events = DrainAllByCommit(queue).Cast<RunLogEvent>().ToArray();
        Assert.Equal(2, events.Length);
        Assert.Equal([3L, 4L], events.Select(e => e.Sequence).ToArray());
        Assert.Equal("[truncated 2 log chunk(s) due to outbound buffer overflow]", events[0].Text);
        Assert.Equal("log-after-drain", events[1].Text);
    }

    [Fact]
    public void TryPeekNext_WhenQueueEmptyAndDroppedLogsExist_FlushesTruncationMarker()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 1);

        Assert.True(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "log-1"));
        Assert.False(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-1"));
        Assert.False(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-2"));

        queue.RemoveCommittedUpTo(1, AcceptedAck(1));
        Assert.Equal(0, queue.PendingCount);
        Assert.True(queue.HasUncommitted);

        var next = queue.TryPeekNext();
        Assert.NotNull(next);
        var marker = Assert.IsType<RunLogEvent>(next.Event);
        Assert.Equal(2, marker.Sequence);
        Assert.Equal(RunLogLevel.Warning, marker.Level);
        Assert.Equal(RunLogSource.Runner, marker.Source);
        Assert.Equal("[truncated 2 log chunk(s) due to outbound buffer overflow]", marker.Text);
        Assert.Equal(0, queue.DroppedLogCount);
    }

    [Fact]
    public async Task RemoveCommittedUpTo_CompletesAckTcsForCommittedEventsOnly()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        var tcs1 = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs2 = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs3 = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.VerifyingProxy), tcs1);
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.PreparingWorkspace), tcs2);
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Running), tcs3);

        var ack = AcceptedAck(2);
        queue.RemoveCommittedUpTo(2, ack);

        Assert.Equal(2, queue.LastCommittedSequence);
        Assert.Equal(1, queue.PendingCount);
        Assert.Equal(ack, await tcs1.Task);
        Assert.Equal(ack, await tcs2.Task);
        Assert.False(tcs3.Task.IsCompleted);
    }

    [Fact]
    public async Task ReconcileCommittedSequence_AdvancesCommittedAndCompletesBufferedAcks()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        var tcs1 = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs2 = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.VerifyingProxy), tcs1);
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Running), tcs2);

        queue.ReconcileCommittedSequence(1);

        Assert.Equal(1, queue.LastCommittedSequence);
        Assert.Equal(1, queue.PendingCount);
        var ack = await tcs1.Task;
        Assert.True(ack.Accepted);
        Assert.Equal(1, ack.LastCommittedSequence);
        Assert.False(tcs2.Task.IsCompleted);

        // Stale heartbeat sequence must be a no-op
        queue.ReconcileCommittedSequence(1);
        Assert.Equal(1, queue.PendingCount);
        Assert.False(tcs2.Task.IsCompleted);
    }

    [Fact]
    public void TryRewindForSequenceGap_ReturnsTrueWhenMissingEventStillBuffered()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.VerifyingProxy)); // seq 1
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.PreparingWorkspace)); // seq 2
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Running)); // seq 3

        var gapAck = new EventAck(Guid.Empty, 3, Accepted: false, Duplicate: false, LastCommittedSequence: 1, EventRejectCode.SequenceGap);
        var recoverable = queue.TryRewindForSequenceGap(gapAck, out var earliest);

        Assert.True(recoverable);
        Assert.Equal(2, earliest);
        Assert.Equal(1, queue.LastCommittedSequence);
        Assert.Equal(2, queue.TryPeekNext()!.Event.Sequence);
    }

    [Fact]
    public void TryRewindForSequenceGap_ReturnsFalseWhenGapIsUnrecoverable()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.VerifyingProxy)); // seq 1
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Running)); // seq 2

        // Simulate seq 1 already removed locally, only seq 2 remains
        queue.RemoveCommittedUpTo(1, AcceptedAck(1));

        // Server says LastCommittedSequence = 0 -> expects 1, but earliest buffered is 2
        var gapAck = new EventAck(Guid.Empty, 2, Accepted: false, Duplicate: false, LastCommittedSequence: 0, EventRejectCode.SequenceGap);
        var recoverable = queue.TryRewindForSequenceGap(gapAck, out var earliest);

        Assert.False(recoverable);
        Assert.Equal(2, earliest);
    }

    [Fact]
    public void TryRewindForSequenceGap_ReturnsFalseWhenBufferIsEmpty()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        var gapAck = new EventAck(Guid.Empty, 1, Accepted: false, Duplicate: false, LastCommittedSequence: 0, EventRejectCode.SequenceGap);

        var recoverable = queue.TryRewindForSequenceGap(gapAck, out var earliest);

        Assert.False(recoverable);
        Assert.Null(earliest);
    }

    [Fact]
    public void ClearingOrExitingQueue_ClearsDroppedLogsAndPreventsTruncationMarkerEmission()
    {
        // MarkExited clears dropped logs and TryPeekNext returns null without emitting a marker
        var exitedQueue = new OutboundEventQueue(RunId, maxPendingEvents: 1);
        Assert.True(exitedQueue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "log-1"));
        Assert.False(exitedQueue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-1"));
        Assert.Equal(1, exitedQueue.DroppedLogCount);

        exitedQueue.MarkExited();

        Assert.Equal(0, exitedQueue.DroppedLogCount);
        Assert.False(exitedQueue.HasUncommitted);
        Assert.Null(exitedQueue.TryPeekNext());
        Assert.Equal(1, exitedQueue.NextSequence);

        // FailAllPending clears dropped logs
        var failedQueue = new OutboundEventQueue(RunId, maxPendingEvents: 1);
        Assert.True(failedQueue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "log-1"));
        Assert.False(failedQueue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-1"));
        failedQueue.FailAllPending(new InvalidOperationException("fatal"));

        Assert.Equal(0, failedQueue.DroppedLogCount);
        Assert.False(failedQueue.HasUncommitted);
        Assert.Null(failedQueue.TryPeekNext());

        // CompleteAllPendingWithAccepted clears dropped logs
        var completedQueue = new OutboundEventQueue(RunId, maxPendingEvents: 1);
        Assert.True(completedQueue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "log-1"));
        Assert.False(completedQueue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "dropped-1"));
        completedQueue.CompleteAllPendingWithAccepted(1);

        Assert.Equal(0, completedQueue.DroppedLogCount);
        Assert.False(completedQueue.HasUncommitted);
        Assert.Null(completedQueue.TryPeekNext());
    }

    [Fact]
    public async Task FailSinglePendingAndResequence_RemovesRejectedEventAndResequencesRemainingContiguously()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        var rejectedTcs = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.VerifyingProxy)); // seq 1 (will be committed)
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Running), rejectedTcs); // seq 2 (will be rejected)
        queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Harness, "after-reject"); // seq 3 -> should become 2
        queue.Enqueue(seq => CreateAgentMessage(seq, "msg")); // seq 4 -> should become 3
        queue.Enqueue(seq => new AuthRequiredEvent(Guid.NewGuid(), RunId, seq, DateTimeOffset.UtcNow, Guid.NewGuid(), "https://auth.test", null, null)); // seq 5 -> 4
        queue.Enqueue(seq => new HarnessSessionUpdatedEvent(Guid.NewGuid(), RunId, seq, DateTimeOffset.UtcNow, "sess-1")); // seq 6 -> 5
        queue.Enqueue(seq => new RunCompletedEvent(Guid.NewGuid(), RunId, seq, DateTimeOffset.UtcNow, RunOutcome.Completed, null, null, null, null)); // seq 7 -> 6

        queue.RemoveCommittedUpTo(1, AcceptedAck(1));
        var rejected = queue.TryPeekNext()!;
        var expectedEx = new RunnerProtocolException(EventRejectCode.InvalidTransition, "bad transition");

        queue.FailSinglePendingAndResequence(rejected, lastCommittedSequence: 1, expectedEx);

        var actualEx = await Assert.ThrowsAsync<RunnerProtocolException>(() => rejectedTcs.Task);
        Assert.Same(expectedEx, actualEx);
        Assert.Equal(6, queue.NextSequence);

        var remaining = DrainAllByCommit(queue);
        Assert.Equal([2L, 3L, 4L, 5L, 6L], remaining.Select(e => e.Sequence).ToArray());
    }

    [Fact]
    public async Task CompleteAllPendingWithAccepted_CompletesAllAcksAndPreservesAccurateLastCommittedSequence()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        var tcs1 = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs2 = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Running), tcs1);
        queue.Enqueue(seq => new RunCompletedEvent(Guid.NewGuid(), RunId, seq, DateTimeOffset.UtcNow, RunOutcome.Completed, null, null, null, null), tcs2, isTerminal: true);

        queue.CompleteAllPendingWithAccepted(lastSequence: 2);

        Assert.Equal(0, queue.PendingCount);
        Assert.Equal(2, queue.LastCommittedSequence);
        Assert.True(queue.IsTerminalSent);

        var ack1 = await tcs1.Task;
        var ack2 = await tcs2.Task;
        Assert.True(ack1.Accepted);
        Assert.Equal(2, ack1.LastCommittedSequence);
        Assert.Equal(ack1, ack2);
    }

    [Fact]
    public async Task FailAllPending_AndMarkExited_FailsPendingAndSubsequentEnqueuesWithFatalError()
    {
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        var tcs1 = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Running), tcs1);

        var fatal = new RunnerProtocolException(EventRejectCode.Unauthorized, "revoked");
        queue.FailAllPending(fatal);
        queue.MarkExited();

        var ex1 = await Assert.ThrowsAsync<RunnerProtocolException>(() => tcs1.Task);
        Assert.Same(fatal, ex1);

        var tcsAfter = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(queue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Cancelling), tcsAfter));
        Assert.False(queue.EnqueueLog(RunLogLevel.Info, RunLogSource.Runner, "ignored"));

        var exAfter = await Assert.ThrowsAsync<RunnerProtocolException>(() => tcsAfter.Task);
        Assert.Same(fatal, exAfter);
    }

    [Fact]
    public async Task MarkExited_WithoutFatalError_FailsNonTerminalAndAcceptsTerminal()
    {
        // Non-terminal exit -> OperationCanceledException for pending, InvalidOperationException for subsequent
        var nonTerminalQueue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        var pendingTcs = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        nonTerminalQueue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Running), pendingTcs);

        nonTerminalQueue.MarkExited();

        await Assert.ThrowsAsync<OperationCanceledException>(() => pendingTcs.Task);

        var afterTcs = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(nonTerminalQueue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Cancelling), afterTcs));
        await Assert.ThrowsAsync<InvalidOperationException>(() => afterTcs.Task);

        // Terminal exit without fatal error -> synthetic accepted ack for pending and subsequent
        var terminalQueue = new OutboundEventQueue(RunId, maxPendingEvents: 10);
        var terminalTcs = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        terminalQueue.Enqueue(
            seq => new RunCompletedEvent(Guid.NewGuid(), RunId, seq, DateTimeOffset.UtcNow, RunOutcome.Completed, null, null, null, null),
            terminalTcs,
            isTerminal: true);

        terminalQueue.MarkExited();

        var ack = await terminalTcs.Task;
        Assert.True(ack.Accepted);

        var afterTerminalTcs = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(terminalQueue.Enqueue(seq => CreateStatusEvent(seq, RunStatus.Running), afterTerminalTcs));
        Assert.True((await afterTerminalTcs.Task).Accepted);
    }

    [Fact]
    public async Task Enqueue_ConcurrentCallers_ProduceStrictlyContiguousUniqueSequences()
    {
        const int count = 100;
        var queue = new OutboundEventQueue(RunId, maxPendingEvents: 512);

        await Task.WhenAll(Enumerable.Range(0, count).Select(i =>
            Task.Run(() => queue.Enqueue(seq => CreateAgentMessage(seq, $"msg-{i}")))));

        Assert.Equal(count, queue.NextSequence);
        var events = DrainAllByCommit(queue);
        Assert.Equal(Enumerable.Range(1, count).Select(i => (long)i).ToArray(), events.Select(e => e.Sequence).ToArray());
    }

    private static List<IRunnerEvent> DrainAllByCommit(OutboundEventQueue queue)
    {
        var list = new List<IRunnerEvent>();
        while (queue.TryPeekNext() is { } next)
        {
            list.Add(next.Event);
            queue.RemoveCommittedUpTo(next.Event.Sequence, AcceptedAck(next.Event.Sequence));
        }

        return list;
    }

    private static EventAck AcceptedAck(long seq) =>
        new(Guid.Empty, seq, Accepted: true, Duplicate: false, LastCommittedSequence: seq);

    private static RunStatusChangedEvent CreateStatusEvent(long seq, RunStatus status) =>
        new(Guid.NewGuid(), RunId, seq, DateTimeOffset.UtcNow, status, RunStatus.Starting, null);

    private static AgentMessageEvent CreateAgentMessage(long seq, string content) =>
        new(Guid.NewGuid(), RunId, seq, DateTimeOffset.UtcNow, Guid.NewGuid(), content, IsFinal: false);
}
