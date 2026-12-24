namespace ControlPlane.Data.Entities;

public class AgentTask
{
    public Guid Id { get; set; }
    public required string Title { get; set; }
    public required string Prompt { get; set; }
    public AgentTaskStatus Status { get; set; } = AgentTaskStatus.Pending;
    public required string RepositoryUrl { get; set; }
    public required string BranchName { get; set; }
    public string? PvcName { get; set; }
    public required string ProxyProfile { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
