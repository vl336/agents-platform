using Shared.Protocol;

namespace ControlPlane.Data.Entities;

public class TaskRun
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public string? PodName { get; set; }
    public string? PvcName { get; set; }
    public required string ProxyProfile { get; set; }
    public HarnessType HarnessType { get; set; } = HarnessType.Mock;
    public Guid? HarnessProfileId { get; set; }
    public RunStatus Status { get; set; } = RunStatus.Starting;
    public RunOutcome? Outcome { get; set; }
    public long LastSequence { get; set; }
    public string? Summary { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ClaimedBy { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? LastHeartbeatAt { get; set; }

    public AgentTask? Task { get; set; }
    public HarnessAccountProfile? HarnessProfile { get; set; }
    public ICollection<TaskMessage> Messages { get; set; } = [];
}
