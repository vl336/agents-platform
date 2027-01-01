using ControlPlane.Data.Entities;
using Shared.Protocol;

namespace ControlPlane.Data.Repositories;

public sealed record AgentTaskSummary(
    Guid Id,
    string Title,
    AgentTaskStatus Status,
    string RepositoryUrl,
    string BranchName,
    HarnessType HarnessType,
    string? VolumeId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public interface IAgentTaskRepository
{
    Task<AgentTask?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<AgentTask?> GetByIdReadOnlyAsync(Guid id, CancellationToken cancellationToken = default);

    Task<AgentTask?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default);

    Task<List<AgentTask>> GetByStatusAsync(
        AgentTaskStatus status,
        int take = 50,
        CancellationToken cancellationToken = default);

    Task<List<AgentTaskSummary>> GetRecentSummariesAsync(
        int take = 50,
        CancellationToken cancellationToken = default);

    Task<AgentTask?> TryLockNextClaimableAsync(
        IReadOnlyCollection<string> excludedVolumes,
        CancellationToken cancellationToken = default);

    Task<int> UpdateVolumeIdAsync(
        Guid id,
        string volumeId,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default);

    Task<int> UpdateStatusIfInAsync(
        Guid id,
        IReadOnlyCollection<AgentTaskStatus> expectedStatuses,
        AgentTaskStatus newStatus,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default);

    void Add(AgentTask task);

    void Update(AgentTask task);
}
