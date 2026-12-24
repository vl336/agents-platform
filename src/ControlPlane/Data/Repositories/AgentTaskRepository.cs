using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Data.Repositories;

public class AgentTaskRepository(ControlPlaneDbContext dbContext) : IAgentTaskRepository
{
    public Task<AgentTask?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.AgentTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    public Task<List<AgentTask>> GetByStatusAsync(
        AgentTaskStatus status,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        if (take < 1)
            throw new ArgumentOutOfRangeException(nameof(take));

        return dbContext.AgentTasks
            .AsNoTracking()
            .Where(t => t.Status == status)
            .OrderByDescending(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .Take(take)
            .ToListAsync(cancellationToken);
    }

    public void Add(AgentTask task) => dbContext.AgentTasks.Add(task);

    public void Update(AgentTask task) => dbContext.AgentTasks.Update(task);
}
