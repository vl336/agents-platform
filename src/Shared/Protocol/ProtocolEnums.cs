namespace Shared.Protocol;

public enum RunStatus
{
    Starting = 0,
    VerifyingProxy = 1,
    PreparingWorkspace = 2,
    Running = 3,
    WaitingForAuth = 4,
    [Obsolete("Unused; retained only for reading legacy database rows.")]
    WaitingForInput = 5,
    Cancelling = 6,
    Completed = 7,
    Failed = 8,
    Cancelled = 9,
    TimedOut = 10
}

public enum RunOutcome
{
    Completed = 0,
    Failed = 1,
    Cancelled = 2,
    TimedOut = 3,
    ProxyCheckFailed = 4
}

public enum RunLogLevel
{
    Debug = 0,
    Info = 1,
    Warning = 2,
    Error = 3
}

public enum RunLogSource
{
    Runner = 0,
    EgressGuard = 1,
    Git = 2,
    Harness = 3
}

public enum HarnessType
{
    Mock = 0,
    Agy = 1
}

public enum EventRejectCode
{
    None = 0,
    Unauthorized = 1,
    ProtocolVersionMismatch = 2,
    SequenceGap = 3,
    SequenceConflict = 4,
    RunAlreadyTerminal = 5,
    PayloadTooLarge = 6,
    InvalidTransition = 7
}

public static class RunStatusExtensions
{
    public static bool IsTerminal(this RunStatus status) =>
        status is RunStatus.Completed
            or RunStatus.Failed
            or RunStatus.Cancelled
            or RunStatus.TimedOut;

    public static RunStatus ToRunStatus(this RunOutcome outcome) => outcome switch
    {
        RunOutcome.Completed => RunStatus.Completed,
        RunOutcome.Failed => RunStatus.Failed,
        RunOutcome.ProxyCheckFailed => RunStatus.Failed,
        RunOutcome.Cancelled => RunStatus.Cancelled,
        RunOutcome.TimedOut => RunStatus.TimedOut,
        _ => RunStatus.Failed
    };
}
