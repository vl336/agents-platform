using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace ControlPlane.Data.Repositories;

public class AgentTaskRepository(ControlPlaneDbContext dbContext) : IAgentTaskRepository
{
    // Select the oldest Pending task that:
    //  1. Has no active (non-terminal) TaskRun for the same TaskId.
    //  2. If VolumeId is set, is not in excludedVolumes and has no active TaskRun for the same VolumeId.
    // Uses FOR UPDATE OF t SKIP LOCKED so concurrent workers never block on or double-claim rows.
    private const string ClaimCandidateSql = """
        SELECT t.*
        FROM "AgentTasks" AS t
        WHERE t."Status" = 'Pending'
          AND (
              t."VolumeId" IS NULL
              OR NOT (t."VolumeId" = ANY(@excludedVolumes))
          )
          AND NOT EXISTS (
              SELECT 1
              FROM "TaskRuns" AS r
              WHERE r."TaskId" = t."Id"
                AND r."Status" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')
          )
          AND (
              t."VolumeId" IS NULL
              OR NOT EXISTS (
                  SELECT 1
                  FROM "TaskRuns" AS r
                  WHERE r."VolumeId" = t."VolumeId"
                    AND r."Status" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')
              )
          )
        ORDER BY t."CreatedAt" ASC, t."Id" ASC
        FOR UPDATE OF t SKIP LOCKED
        LIMIT 1
        """;

    public Task<AgentTask?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.AgentTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    public Task<AgentTask?> GetByIdReadOnlyAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.AgentTasks
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    public Task<AgentTask?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.AgentTasks
            .FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {id} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);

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

    public Task<List<AgentTaskSummary>> GetRecentSummariesAsync(
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        if (take < 1)
            throw new ArgumentOutOfRangeException(nameof(take));

        return dbContext.AgentTasks
            .AsNoTracking()
            .OrderByDescending(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .Take(take)
            .Select(t => new AgentTaskSummary(
                t.Id,
                t.Title,
                t.Status,
                t.RepositoryUrl,
                t.BranchName,
                t.HarnessType,
                t.VolumeId,
                t.CreatedAt,
                t.UpdatedAt))
            .ToListAsync(cancellationToken);
    }

    public Task<AgentTask?> TryLockNextClaimableAsync(
        IReadOnlyCollection<string> excludedVolumes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(excludedVolumes);

        var excludedVolumesParam = new NpgsqlParameter("excludedVolumes", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = excludedVolumes.Count == 0 ? Array.Empty<string>() : excludedVolumes.ToArray()
        };

        return dbContext.AgentTasks
            .FromSqlRaw(ClaimCandidateSql, excludedVolumesParam)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task<int> UpdateVolumeIdAsync(
        Guid id,
        string volumeId,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default) =>
        dbContext.AgentTasks
            .Where(t => t.Id == id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(t => t.VolumeId, volumeId)
                      .SetProperty(t => t.UpdatedAt, updatedAt),
                cancellationToken);

    public Task<int> UpdateStatusIfInAsync(
        Guid id,
        IReadOnlyCollection<AgentTaskStatus> expectedStatuses,
        AgentTaskStatus newStatus,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedStatuses);

        if (expectedStatuses.Count == 0)
        {
            return Task.FromResult(0);
        }

        return dbContext.AgentTasks
            .Where(t => t.Id == id && expectedStatuses.Contains(t.Status))
            .ExecuteUpdateAsync(
                s => s.SetProperty(t => t.Status, newStatus)
                      .SetProperty(t => t.UpdatedAt, updatedAt),
                cancellationToken);
    }

    public void Add(AgentTask task) => dbContext.AgentTasks.Add(task);

    public void Update(AgentTask task) => dbContext.AgentTasks.Update(task);
}
