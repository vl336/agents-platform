using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shared.Protocol;

namespace ControlPlane.Data;

public sealed record ClaimedTaskRun(AgentTask Task, TaskRun Run);

public interface ITaskQueueService
{
    /// <summary>
    /// Atomically claims the next eligible Pending task using PostgreSQL
    /// <c>FOR UPDATE SKIP LOCKED</c> and per-PVC advisory locking, guaranteeing that
    /// concurrent workers never claim the same task twice and never start a second active
    /// run on an already occupied PVC.
    /// </summary>
    Task<ClaimedTaskRun?> TryClaimNextTaskAsync(
        string workerId,
        CancellationToken cancellationToken = default);
}

public sealed class PostgresTaskQueueService(
    IDbContextFactory<ControlPlaneDbContext> dbContextFactory) : ITaskQueueService
{
    private const int MaxCandidateAttempts = 16;

    // Select the oldest Pending task that:
    //  1. Has no active (non-terminal) TaskRun for the same TaskId.
    //  2. If PvcName is set, has no active (non-terminal) TaskRun for the same PvcName.
    //  3. If HarnessProfileId is set, the profile is Active (or Cooldown has expired).
    //  4. Is not in the excluded task IDs (skipped in this call due to concurrent PVC lock contention).
    // Uses FOR UPDATE OF t SKIP LOCKED so concurrent workers never block on or double-claim rows.
    private const string ClaimCandidateSql = """
        SELECT t.*
        FROM "AgentTasks" AS t
        WHERE t."Status" = 'Pending'
          AND NOT (t."Id" = ANY(@excludedIds))
          AND NOT EXISTS (
              SELECT 1
              FROM "TaskRuns" AS r
              WHERE r."TaskId" = t."Id"
                AND r."Status" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')
          )
          AND (
              t."PvcName" IS NULL
              OR NOT EXISTS (
                  SELECT 1
                  FROM "TaskRuns" AS r
                  WHERE r."PvcName" = t."PvcName"
                    AND r."Status" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')
              )
          )
          AND (
              t."HarnessProfileId" IS NULL
              OR EXISTS (
                  SELECT 1
                  FROM "HarnessAccountProfiles" AS p
                  WHERE p."Id" = t."HarnessProfileId"
                    AND (
                        p."Status" = 'Active'
                        OR (p."Status" = 'Cooldown' AND (p."CooldownUntil" IS NULL OR p."CooldownUntil" <= now()))
                    )
              )
          )
        ORDER BY t."CreatedAt" ASC, t."Id" ASC
        FOR UPDATE OF t SKIP LOCKED
        LIMIT 1
        """;

    public async Task<ClaimedTaskRun?> TryClaimNextTaskAsync(
        string workerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async ct =>
            {
                var excludedIds = new List<Guid>();

                for (var attempt = 0; attempt < MaxCandidateAttempts; attempt++)
                {
                    await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var excludedParam = new NpgsqlParameter("excludedIds", excludedIds.ToArray());

                        var task = await db.AgentTasks
                            .FromSqlRaw(ClaimCandidateSql, excludedParam)
                            .FirstOrDefaultAsync(ct)
                            .ConfigureAwait(false);

                        if (task is null)
                        {
                            await tx.RollbackAsync(ct).ConfigureAwait(false);
                            return null;
                        }

                        // Acquire a transaction-scoped advisory lock keyed by PvcName (when present)
                        // so two concurrent workers claiming two different tasks sharing the same PVC
                        // cannot both pass the NOT EXISTS check before either commits its TaskRun.
                        if (!string.IsNullOrWhiteSpace(task.PvcName))
                        {
                            var lockKey = $"pvc:{task.PvcName}";
                            var acquired = await db.Database
                                .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtext({lockKey})) AS \"Value\"")
                                .SingleAsync(ct)
                                .ConfigureAwait(false);

                            if (!acquired)
                            {
                                await tx.RollbackAsync(ct).ConfigureAwait(false);
                                db.ChangeTracker.Clear();
                                excludedIds.Add(task.Id);
                                continue;
                            }

                            // Re-check after acquiring the PVC lock to close the race window.
                            var pvcBusy = await db.TaskRuns.AnyAsync(
                                r => r.PvcName == task.PvcName &&
                                     r.Status != RunStatus.Completed &&
                                     r.Status != RunStatus.Failed &&
                                     r.Status != RunStatus.Cancelled &&
                                     r.Status != RunStatus.TimedOut,
                                ct).ConfigureAwait(false);

                            if (pvcBusy)
                            {
                                await tx.RollbackAsync(ct).ConfigureAwait(false);
                                db.ChangeTracker.Clear();
                                excludedIds.Add(task.Id);
                                continue;
                            }
                        }

                        var now = DateTimeOffset.UtcNow;
                        task.Status = AgentTaskStatus.Running;
                        task.UpdatedAt = now;

                        var run = new TaskRun
                        {
                            Id = Guid.NewGuid(),
                            TaskId = task.Id,
                            PvcName = task.PvcName,
                            ProxyProfile = task.ProxyProfile,
                            HarnessType = task.HarnessType,
                            HarnessProfileId = task.HarnessProfileId,
                            Status = RunStatus.Starting,
                            ClaimedBy = workerId,
                            StartedAt = now
                        };

                        db.TaskRuns.Add(run);
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        await tx.CommitAsync(ct).ConfigureAwait(false);

                        return new ClaimedTaskRun(task, run);
                    }
                    catch
                    {
                        await tx.RollbackAsync(ct).ConfigureAwait(false);
                        throw;
                    }
                }

                return null;
            },
            cancellationToken).ConfigureAwait(false);
    }
}
