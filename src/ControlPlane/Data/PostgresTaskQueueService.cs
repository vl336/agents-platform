using ControlPlane.Data.Entities;
using ControlPlane.Data.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Npgsql;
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
    IUnitOfWorkFactory<IControlPlaneUnitOfWork> unitOfWorkFactory) : ITaskQueueService
{
    private const int MaxCandidateAttempts = 32;

    public async Task<ClaimedTaskRun?> TryClaimNextTaskAsync(
        string workerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        var excludedPvcs = new List<string>();

        for (var attempt = 0; attempt < MaxCandidateAttempts; attempt++)
        {
            try
            {
                var outcome = await unitOfWorkFactory.ExecuteAsync(
                    async uow =>
                    {
                        var task = await uow.AgentTasks
                            .TryLockNextClaimableAsync(excludedPvcs, cancellationToken)
                            .ConfigureAwait(false);

                        if (task is null)
                        {
                            return ClaimAttemptResult.NoneAvailable;
                        }

                        // Acquire a 64-bit transaction-scoped advisory lock keyed by PvcName (when present)
                        // so two concurrent workers claiming two different tasks sharing the same PVC
                        // cannot both pass the NOT EXISTS check before either commits its TaskRun.
                        if (!string.IsNullOrWhiteSpace(task.PvcName))
                        {
                            var acquired = await uow
                                .TryAcquireAdvisoryTransactionLockAsync($"pvc:{task.PvcName}", cancellationToken)
                                .ConfigureAwait(false);

                            if (!acquired)
                            {
                                return ClaimAttemptResult.SkipPvc(task.PvcName);
                            }

                            var pvcBusy = await uow.TaskRuns
                                .HasActiveByPvcNameAsync(task.PvcName, cancellationToken)
                                .ConfigureAwait(false);

                            if (pvcBusy)
                            {
                                return ClaimAttemptResult.SkipPvc(task.PvcName);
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
                            Status = RunStatus.Starting,
                            ClaimedBy = workerId,
                            StartedAt = now
                        };

                        uow.TaskRuns.Add(run);
                        return ClaimAttemptResult.Claimed(new ClaimedTaskRun(task, run));
                    },
                    cancellationToken).ConfigureAwait(false);

                if (outcome.ClaimedRun is not null)
                {
                    return outcome.ClaimedRun;
                }

                if (outcome.ExcludedPvc is not null)
                {
                    excludedPvcs.Add(outcome.ExcludedPvc);
                    continue;
                }

                return null;
            }
            catch (DbUpdateException ex) when (IsActiveRunUniqueViolation(ex))
            {
                // Contention race caught by DB unique partial index; retry next candidate.
            }
        }

        return null;
    }

    private static bool IsActiveRunUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException pg &&
        pg.SqlState == PostgresErrorCodes.UniqueViolation &&
        pg.ConstraintName is "IX_TaskRuns_ActivePvcName" or "IX_TaskRuns_ActiveTaskId";

    private readonly record struct ClaimAttemptResult(ClaimedTaskRun? ClaimedRun, string? ExcludedPvc)
    {
        public static ClaimAttemptResult NoneAvailable => default;
        public static ClaimAttemptResult Claimed(ClaimedTaskRun run) => new(run, null);
        public static ClaimAttemptResult SkipPvc(string pvcName) => new(null, pvcName);
    }
}
