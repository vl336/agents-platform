using Shared.Protocol;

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
    public HarnessType HarnessType { get; set; } = HarnessType.Mock;
    public Guid? HarnessProfileId { get; set; }
    public string? OptionsJson { get; set; }
    public string? ExternalProvider { get; set; }
    public string? ExternalKey { get; set; }
    public string? ExternalMetadataJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public HarnessAccountProfile? HarnessProfile { get; set; }
    public ICollection<TaskRun> Runs { get; set; } = [];
    public ICollection<TaskMessage> Messages { get; set; } = [];
}
