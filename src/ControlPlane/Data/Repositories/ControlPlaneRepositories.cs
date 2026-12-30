using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Shared.Protocol;

namespace ControlPlane.Data.Repositories;

public interface ITaskRunRepository
{
    Task<TaskRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<TaskRun?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default);
    Task<TaskRun?> GetActiveByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<TaskRun?> GetActiveByTaskIdForUpdateAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<TaskRun?> GetActiveByPvcNameAsync(string pvcName, CancellationToken cancellationToken = default);
    Task<bool> HasActiveByPvcNameAsync(string pvcName, CancellationToken cancellationToken = default);
    Task<Guid?> GetIdByTaskIdAndStatusAsync(Guid taskId, RunStatus status, CancellationToken cancellationToken = default);
    Task<List<TaskRun>> GetAllActiveAsync(CancellationToken cancellationToken = default);
    Task<List<TaskRun>> GetByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<List<TaskRun>> GetRecentByTaskIdAsync(Guid taskId, int take = 50, CancellationToken cancellationToken = default);
    Task<int> UpdateSandboxNamesAsync(Guid id, string podName, string pvcName, CancellationToken cancellationToken = default);
    Task<int> MarkFailedAsync(Guid id, string errorCode, string errorMessage, DateTimeOffset completedAt, CancellationToken cancellationToken = default);
    Task<int> TryMarkTerminalIfActiveAsync(
        Guid id,
        RunStatus targetStatus,
        RunOutcome outcome,
        string errorCode,
        string errorMessage,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default);
    void Add(TaskRun run);
    void Update(TaskRun run);
}

public class TaskRunRepository(ControlPlaneDbContext dbContext) : ITaskRunRepository
{
    private static readonly RunStatus[] TerminalStatuses =
        [RunStatus.Completed, RunStatus.Failed, RunStatus.Cancelled, RunStatus.TimedOut];

    public Task<TaskRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public Task<TaskRun?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns
            .FromSqlInterpolated($"SELECT * FROM \"TaskRuns\" WHERE \"Id\" = {id} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);

    public Task<TaskRun?> GetActiveByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns.FirstOrDefaultAsync(
            r => r.TaskId == taskId && !TerminalStatuses.Contains(r.Status),
            cancellationToken);

    public Task<TaskRun?> GetActiveByTaskIdForUpdateAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns
            .FromSqlInterpolated($"""
                SELECT * FROM "TaskRuns"
                WHERE "TaskId" = {taskId}
                  AND "Status" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<TaskRun?> GetActiveByPvcNameAsync(string pvcName, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns.FirstOrDefaultAsync(
            r => r.PvcName == pvcName && !TerminalStatuses.Contains(r.Status),
            cancellationToken);

    public Task<bool> HasActiveByPvcNameAsync(string pvcName, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns.AnyAsync(
            r => r.PvcName == pvcName && !TerminalStatuses.Contains(r.Status),
            cancellationToken);

    public Task<Guid?> GetIdByTaskIdAndStatusAsync(Guid taskId, RunStatus status, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns
            .AsNoTracking()
            .Where(r => r.TaskId == taskId && r.Status == status)
            .Select(r => (Guid?)r.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<List<TaskRun>> GetAllActiveAsync(CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns
            .AsNoTracking()
            .Where(r => !TerminalStatuses.Contains(r.Status))
            .ToListAsync(cancellationToken);

    public Task<List<TaskRun>> GetByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns
            .AsNoTracking()
            .Where(r => r.TaskId == taskId)
            .OrderByDescending(r => r.StartedAt)
            .ThenBy(r => r.Id)
            .ToListAsync(cancellationToken);

    public async Task<List<TaskRun>> GetRecentByTaskIdAsync(
        Guid taskId,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        if (take < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(take));
        }

        var runs = await dbContext.TaskRuns
            .AsNoTracking()
            .Where(r => r.TaskId == taskId)
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Take(take)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        runs.Reverse();
        return runs;
    }

    public Task<int> UpdateSandboxNamesAsync(
        Guid id,
        string podName,
        string pvcName,
        CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns
            .Where(r => r.Id == id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.PodName, podName)
                      .SetProperty(r => r.PvcName, pvcName),
                cancellationToken);

    public Task<int> MarkFailedAsync(
        Guid id,
        string errorCode,
        string errorMessage,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns
            .Where(r => r.Id == id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, RunStatus.Failed)
                      .SetProperty(r => r.Outcome, RunOutcome.Failed)
                      .SetProperty(r => r.ErrorCode, errorCode)
                      .SetProperty(r => r.ErrorMessage, errorMessage)
                      .SetProperty(r => r.Summary, errorMessage)
                      .SetProperty(r => r.CompletedAt, completedAt),
                cancellationToken);

    public Task<int> TryMarkTerminalIfActiveAsync(
        Guid id,
        RunStatus targetStatus,
        RunOutcome outcome,
        string errorCode,
        string errorMessage,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default) =>
        dbContext.TaskRuns
            .Where(r => r.Id == id && !TerminalStatuses.Contains(r.Status))
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, targetStatus)
                      .SetProperty(r => r.Outcome, outcome)
                      .SetProperty(r => r.ErrorCode, errorCode)
                      .SetProperty(r => r.ErrorMessage, errorMessage)
                      .SetProperty(r => r.Summary, errorMessage)
                      .SetProperty(r => r.CompletedAt, completedAt),
                cancellationToken);

    public void Add(TaskRun run) => dbContext.TaskRuns.Add(run);

    public void Update(TaskRun run) => dbContext.TaskRuns.Update(run);
}

public interface ITaskMessageRepository
{
    Task<List<TaskMessage>> GetByTaskIdAsync(Guid taskId, int take = 200, CancellationToken cancellationToken = default);
    Task<List<TaskMessage>> GetRecentByTaskIdAsync(Guid taskId, int take = 200, bool includeLogs = true, CancellationToken cancellationToken = default);
    Task<bool> ExistsByEventIdAsync(Guid eventId, CancellationToken cancellationToken = default);
    Task<bool> ExistsByRunAndEventIdAsync(Guid runId, Guid eventId, CancellationToken cancellationToken = default);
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

    public async Task<List<TaskMessage>> GetRecentByTaskIdAsync(
        Guid taskId,
        int take = 200,
        bool includeLogs = true,
        CancellationToken cancellationToken = default)
    {
        if (take < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(take));
        }

        var query = dbContext.TaskMessages
            .AsNoTracking()
            .Where(m => m.TaskId == taskId);

        if (!includeLogs)
        {
            query = query.Where(m => m.Kind != TaskMessageKind.Log);
        }

        var messages = await query
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Sequence)
            .ThenByDescending(m => m.Id)
            .Take(take)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        messages.Reverse();
        return messages;
    }

    public Task<bool> ExistsByEventIdAsync(Guid eventId, CancellationToken cancellationToken = default) =>
        dbContext.TaskMessages.AnyAsync(m => m.EventId == eventId, cancellationToken);

    public Task<bool> ExistsByRunAndEventIdAsync(Guid runId, Guid eventId, CancellationToken cancellationToken = default) =>
        dbContext.TaskMessages.AnyAsync(m => m.RunId == runId && m.EventId == eventId, cancellationToken);

    public void Add(TaskMessage message) => dbContext.TaskMessages.Add(message);
}

public interface IProxyProfileRepository
{
    Task<ProxyProfileEntity?> GetByNameAsync(string name, CancellationToken cancellationToken = default);
    Task<ProxyProfileEntity?> GetByNameReadOnlyAsync(string name, CancellationToken cancellationToken = default);
    Task<List<ProxyProfileEntity>> GetAllAsync(CancellationToken cancellationToken = default);
    void Add(ProxyProfileEntity profile);
    void Update(ProxyProfileEntity profile);
}

public class ProxyProfileRepository(ControlPlaneDbContext dbContext) : IProxyProfileRepository
{
    public Task<ProxyProfileEntity?> GetByNameAsync(string name, CancellationToken cancellationToken = default) =>
        dbContext.ProxyProfiles.FirstOrDefaultAsync(p => p.Name == name, cancellationToken);

    public Task<ProxyProfileEntity?> GetByNameReadOnlyAsync(string name, CancellationToken cancellationToken = default) =>
        dbContext.ProxyProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Name == name, cancellationToken);

    public Task<List<ProxyProfileEntity>> GetAllAsync(CancellationToken cancellationToken = default) =>
        dbContext.ProxyProfiles
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);

    public void Add(ProxyProfileEntity profile) => dbContext.ProxyProfiles.Add(profile);

    public void Update(ProxyProfileEntity profile) => dbContext.ProxyProfiles.Update(profile);
}
