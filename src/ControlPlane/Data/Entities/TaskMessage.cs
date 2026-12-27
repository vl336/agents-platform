namespace ControlPlane.Data.Entities;

public enum TaskMessageKind
{
    UserMessage = 0,
    AgentMessage = 1,
    Log = 2,
    StatusChange = 3,
    AuthRequest = 4,
    UserInputRequest = 5,
    SystemEvent = 6
}

public class TaskMessage
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public Guid? RunId { get; set; }
    public TaskMessageKind Kind { get; set; }
    public long? Sequence { get; set; }
    public Guid? EventId { get; set; }
    public required string Content { get; set; }
    public string? MetadataJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public AgentTask? Task { get; set; }
    public TaskRun? Run { get; set; }
}
