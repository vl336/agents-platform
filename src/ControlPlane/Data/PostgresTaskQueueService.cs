using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Shared.Protocol;

namespace ControlPlane.Data;

public sealed record ClaimedTaskRun(AgentTask Task, TaskRun Run);

public interface ITaskQueueService
{
    /// <summary>
    /// Atomically claims the next eligible Pending task using PostgreSQL
    /// <c>FOR UPDATE SKIP LOCKED</c> and 64-bit per-PVC advisory locking, guaranteeing that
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
    private const int MaxCandidateAttempts = 32;

    // Select the oldest Pending task that:
    //  1. Has an enabled ProxyProfile in ProxyProfiles.
    //  2. Has no active (non-terminal) TaskRun for the same TaskId.
    //  3. If PvcName is set, is not in excludedPvcs and has no active TaskRun for the same PvcName.
    //  4. If HarnessProfileId is set, the profile matches HarnessType and is Active (or Cooldown has expired).
    //  5. Is not in excludedIds.
    // Uses FOR UPDATE OF t SKIP LOCKED so concurrent workers never block on or double-claim rows.
    private const string ClaimCandidateSql = """
        SELECT t.*
        FROM "AgentTasks" AS t
        WHERE t."Status" = 'Pending'
          AND NOT (t."Id" = ANY(@excludedIds))
          AND (
              t."PvcName" IS NULL
              OR NOT (t."PvcName" = ANY(@excludedPvcs))
          )
          AND EXISTS (
              SELECT 1
              FROM "ProxyProfiles" AS pp
              WHERE pp."Name" = t."ProxyProfile"
                AND pp."IsEnabled" = TRUE
          )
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
                    AND p."HarnessType" = t."HarnessType"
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

        await using var strategyProbeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = strategyProbeDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async ct =>
            {
                // Fresh DbContext per retry attempt prevents stale tracked entities across retries.
                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

                var excludedIds = new List<Guid>();
                var excludedPvcs = new List<string>();

                for (var attempt = 0; attempt < MaxCandidateAttempts; attempt++)
                {
                    await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var excludedIdsParam = new NpgsqlParameter("excludedIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
                        {
                            Value = excludedIds.ToArray()
                        };
                        var excludedPvcsParam = new NpgsqlParameter("excludedPvcs", NpgsqlDbType.Array | NpgsqlDbType.Text)
                        {
                            Value = excludedPvcs.ToArray()
                        };

                        var task = await db.AgentTasks
                            .FromSqlRaw(ClaimCandidateSql, excludedIdsParam, excludedPvcsParam)
                            .FirstOrDefaultAsync(ct)
                            .ConfigureAwait(false);

                        if (task is null)
                        {
                            await TryRollbackAsync(tx).ConfigureAwait(false);
                            return null;
                        }

                        // Acquire a 64-bit transaction-scoped advisory lock keyed by PvcName (when present)
                        // so two concurrent workers claiming two different tasks sharing the same PVC
                        // cannot both pass the NOT EXISTS check before either commits its TaskRun.
                        if (!string.IsNullOrWhiteSpace(task.PvcName))
                        {
                            var lockKey = $"pvc:{task.PvcName}";
                            var acquired = await db.Database
                                .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtextextended({lockKey}, 0)) AS \"Value\"")
                                .SingleAsync(ct)
                                .ConfigureAwait(false);

                            if (!acquired)
                            {
                                await TryRollbackAsync(tx).ConfigureAwait(false);
                                db.ChangeTracker.Clear();
                                excludedPvcs.Add(task.PvcName);
                                continue;
                            }

                            var pvcBusy = await db.TaskRuns.AnyAsync(
                                r => r.PvcName == task.PvcName &&
                                     r.Status != RunStatus.Completed &&
                                     r.Status != RunStatus.Failed &&
                                     r.Status != RunStatus.Cancelled &&
                                     r.Status != RunStatus.TimedOut,
                                ct).ConfigureAwait(false);

                            if (pvcBusy)
                            {
                                await TryRollbackAsync(tx).ConfigureAwait(false);
                                db.ChangeTracker.Clear();
                                excludedPvcs.Add(task.PvcName);
                                continue;
                            }
                        }

                        var now = DateTimeOffset.UtcNow;

                        // Reset expired Cooldown profile back to Active atomically when claiming a task.
                        if (task.HarnessProfileId is { } profileId)
                        {
                            var profile = await db.HarnessAccountProfiles
                                .FirstOrDefaultAsync(p => p.Id == profileId, ct)
                                .ConfigureAwait(false);

                            if (profile is not null &&
                                profile.Status == HarnessAccountStatus.Cooldown &&
                                (profile.CooldownUntil is null || profile.CooldownUntil <= now))
                            {
                                profile.Status = HarnessAccountStatus.Active;
                                profile.CooldownUntil = null;
                                profile.StatusReason = null;
                                profile.UpdatedAt = now;
                            }
                        }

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
                    catch (DbUpdateException ex) when (IsActiveRunUniqueViolation(ex))
                    {
                        await TryRollbackAsync(tx).ConfigureAwait(false);
                        db.ChangeTracker.Clear();
                        // Contention race caught by DB unique partial index; retry next candidate.
                    }
                    catch
                    {
                        await TryRollbackAsync(tx).ConfigureAwait(false);
                        db.ChangeTracker.Clear();
                        throw;
                    }
                }

                return null;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static bool IsActiveRunUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException pg &&
        pg.SqlState == PostgresErrorCodes.UniqueViolation &&
        pg.ConstraintName is "IX_TaskRuns_ActivePvcName" or "IX_TaskRuns_ActiveTaskId";

    private static async Task TryRollbackAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Preserve the original exception for retry classification.
        }
    }
}
