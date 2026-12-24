using ControlPlane.Data.Entities;

namespace ControlPlane.Data.Repositories;

public interface IAgentTaskRepository
{
    Task<AgentTask?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<List<AgentTask>> GetByStatusAsync(
        AgentTaskStatus status,
        int take = 50,
        CancellationToken cancellationToken = default);

    void Add(AgentTask task);

    void Update(AgentTask task);
}
