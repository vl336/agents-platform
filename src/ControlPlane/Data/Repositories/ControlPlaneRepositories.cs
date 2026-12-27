using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Shared.Protocol;

namespace ControlPlane.Data.Repositories;

public interface ITaskRunRepository
{
    Task<TaskRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<TaskRun?> GetActiveByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<TaskRun?> GetActiveByPvcNameAsync(string pvcName, CancellationToken cancellationToken = default);
    Task<List<TaskRun>> GetByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default);
    void Add(TaskRun run);
    void Update(TaskRun run);
}

public class TaskRunRepository(ControlPlaneDbContext dbContext) : ITaskRunRepository
{
    private static readonly RunStatus[] TerminalStatuses =
        [RunStatus.Completed, RunStatus.Failed, RunStatus.Cancelled, RunStatus.TimedOut];

    public Task<TaskRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public Task<TaskRun?> GetActiveByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns.FirstOrDefaultAsync(
            r => r.TaskId == taskId && !TerminalStatuses.Contains(r.Status),
            cancellationToken);

    public Task<TaskRun?> GetActiveByPvcNameAsync(string pvcName, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns.FirstOrDefaultAsync(
            r => r.PvcName == pvcName && !TerminalStatuses.Contains(r.Status),
            cancellationToken);

    public Task<List<TaskRun>> GetByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns
            .AsNoTracking()
            .Where(r => r.TaskId == taskId)
            .OrderByDescending(r => r.StartedAt)
            .ThenBy(r => r.Id)
            .ToListAsync(cancellationToken);

    public void Add(TaskRun run) => dbContext.TaskRuns.Add(run);

    public void Update(TaskRun run) => dbContext.TaskRuns.Update(run);
}

public interface ITaskMessageRepository
{
    Task<List<TaskMessage>> GetByTaskIdAsync(Guid taskId, int take = 200, CancellationToken cancellationToken = default);
    Task<bool> ExistsByEventIdAsync(Guid eventId, CancellationToken cancellationToken = default);
    void Add(TaskMessage message);
}

public class TaskMessageRepository(ControlPlaneDbContext dbContext) : ITaskMessageRepository
{
    public Task<List<TaskMessage>> GetByTaskIdAsync(Guid taskId, int take = 200, CancellationToken cancellationToken = default)
    {
        if (take < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(take));
        }

        return dbContext.TaskMessages
            .AsNoTracking()
            .Where(m => m.TaskId == taskId)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Sequence)
            .ThenBy(m => m.Id)
            .Take(take)
            .ToListAsync(cancellationToken);
    }

    public Task<bool> ExistsByEventIdAsync(Guid eventId, CancellationToken cancellationToken = default) =>
        dbContext.TaskMessages.AnyAsync(m => m.EventId == eventId, cancellationToken);

    public void Add(TaskMessage message) => dbContext.TaskMessages.Add(message);
}

public interface IProxyProfileRepository
{
    Task<ProxyProfileEntity?> GetByNameAsync(string name, CancellationToken cancellationToken = default);
    Task<List<ProxyProfileEntity>> GetAllAsync(CancellationToken cancellationToken = default);
    void Add(ProxyProfileEntity profile);
    void Update(ProxyProfileEntity profile);
}

public class ProxyProfileRepository(ControlPlaneDbContext dbContext) : IProxyProfileRepository
{
    public Task<ProxyProfileEntity?> GetByNameAsync(string name, CancellationToken cancellationToken = default) =>
        dbContext.ProxyProfiles.FirstOrDefaultAsync(p => p.Name == name, cancellationToken);

    public Task<List<ProxyProfileEntity>> GetAllAsync(CancellationToken cancellationToken = default) =>
        dbContext.ProxyProfiles
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);

    public void Add(ProxyProfileEntity profile) => dbContext.ProxyProfiles.Add(profile);

    public void Update(ProxyProfileEntity profile) => dbContext.ProxyProfiles.Update(profile);
}

public interface IHarnessAccountProfileRepository
{
    Task<HarnessAccountProfile?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<HarnessAccountProfile?> GetByNameAsync(string name, CancellationToken cancellationToken = default);
    Task<List<HarnessAccountProfile>> GetAllAsync(CancellationToken cancellationToken = default);
    void Add(HarnessAccountProfile profile);
    void Update(HarnessAccountProfile profile);
}

public class HarnessAccountProfileRepository(ControlPlaneDbContext dbContext) : IHarnessAccountProfileRepository
{
    public Task<HarnessAccountProfile?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.HarnessAccountProfiles.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    public Task<HarnessAccountProfile?> GetByNameAsync(string name, CancellationToken cancellationToken = default) =>
        dbContext.HarnessAccountProfiles.FirstOrDefaultAsync(p => p.Name == name, cancellationToken);

    public Task<List<HarnessAccountProfile>> GetAllAsync(CancellationToken cancellationToken = default) =>
        dbContext.HarnessAccountProfiles
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);

    public void Add(HarnessAccountProfile profile) => dbContext.HarnessAccountProfiles.Add(profile);

    public void Update(HarnessAccountProfile profile) => dbContext.HarnessAccountProfiles.Update(profile);
}
