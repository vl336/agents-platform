namespace ControlPlane.Data.Entities;

public enum AgentTaskStatus
{
    Pending = 0,
    Running = 1,
    WaitingForUser = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5
}
