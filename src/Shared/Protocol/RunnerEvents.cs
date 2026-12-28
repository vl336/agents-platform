namespace Shared.Protocol;

public interface IRunnerEvent
{
    Guid EventId { get; }
    Guid RunId { get; }
    long Sequence { get; }
    DateTimeOffset Timestamp { get; }
}

public sealed record EventAck(
    Guid EventId,
    long Sequence,
    bool Accepted,
    bool Duplicate,
    long LastCommittedSequence,
    EventRejectCode? RejectCode = null,
    string? ErrorMessage = null);

public sealed record PodReadyEvent(
    Guid EventId,
    Guid RunId,
    long Sequence,
    DateTimeOffset Timestamp,
    string PodName,
    string RunnerVersion,
    string ProtocolVersion) : IRunnerEvent;

public sealed record RunStatusChangedEvent(
    Guid EventId,
    Guid RunId,
    long Sequence,
    DateTimeOffset Timestamp,
    RunStatus Status,
    RunStatus? PreviousStatus = null,
    string? Message = null) : IRunnerEvent;

public sealed record RunLogEvent(
    Guid EventId,
    Guid RunId,
    long Sequence,
    DateTimeOffset Timestamp,
    RunLogLevel Level,
    RunLogSource Source,
    string Text) : IRunnerEvent;

public sealed record AgentMessageEvent(
    Guid EventId,
    Guid RunId,
    long Sequence,
    DateTimeOffset Timestamp,
    Guid MessageId,
    string Content,
    bool IsFinal = false) : IRunnerEvent;

public sealed record AuthRequiredEvent(
    Guid EventId,
    Guid RunId,
    long Sequence,
    DateTimeOffset Timestamp,
    Guid RequestId,
    string AuthUrl,
    string? Instructions = null,
    DateTimeOffset? ExpiresAt = null) : IRunnerEvent;

public sealed record UserInputRequiredEvent(
    Guid EventId,
    Guid RunId,
    long Sequence,
    DateTimeOffset Timestamp,
    Guid RequestId,
    string Question,
    IReadOnlyList<string>? Options = null) : IRunnerEvent;

public sealed record RunCompletedEvent(
    Guid EventId,
    Guid RunId,
    long Sequence,
    DateTimeOffset Timestamp,
    RunOutcome Outcome,
    string? Summary = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    DateTimeOffset? RetryAfter = null) : IRunnerEvent;

public sealed record SessionStateUpdatedEvent(
    Guid EventId,
    Guid RunId,
    long Sequence,
    DateTimeOffset Timestamp,
    string SessionBundleBase64) : IRunnerEvent;

public sealed record HeartbeatMessage(
    Guid RunId,
    RunStatus Status,
    long LastSequence,
    DateTimeOffset Timestamp);

public sealed record HeartbeatAck(
    DateTimeOffset ServerTime,
    bool CancelRequested = false,
    long LastCommittedSequence = 0,
    string? RefreshedToken = null);
