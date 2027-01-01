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
    /// <c>FOR UPDATE SKIP LOCKED</c> and 64-bit per-volume advisory locking, guaranteeing that
    /// concurrent workers never claim the same task twice and never start a second active
    /// run on an already occupied volume.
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

        var excludedVolumes = new List<string>();

        for (var attempt = 0; attempt < MaxCandidateAttempts; attempt++)
        {
            try
            {
                var outcome = await unitOfWorkFactory.ExecuteAsync(
                    async uow =>
                    {
                        var task = await uow.AgentTasks
                            .TryLockNextClaimableAsync(excludedVolumes, cancellationToken)
                            .ConfigureAwait(false);

                        if (task is null)
                        {
                            return ClaimAttemptResult.NoneAvailable;
                        }

                        // Acquire a 64-bit transaction-scoped advisory lock keyed by VolumeId (when present)
                        // so two concurrent workers claiming two different tasks sharing the same volume
                        // cannot both pass the NOT EXISTS check before either commits its TaskRun.
                        if (!string.IsNullOrWhiteSpace(task.VolumeId))
                        {
                            var acquired = await uow
                                .TryAcquireAdvisoryTransactionLockAsync($"volume:{task.VolumeId}", cancellationToken)
                                .ConfigureAwait(false);

                            if (!acquired)
                            {
                                return ClaimAttemptResult.SkipVolume(task.VolumeId);
                            }

                            var volumeBusy = await uow.TaskRuns
                                .HasActiveByVolumeIdAsync(task.VolumeId, cancellationToken)
                                .ConfigureAwait(false);

                            if (volumeBusy)
                            {
                                return ClaimAttemptResult.SkipVolume(task.VolumeId);
                            }
                        }

                        var now = DateTimeOffset.UtcNow;

                        task.Status = AgentTaskStatus.Running;
                        task.UpdatedAt = now;

                        var run = new TaskRun
                        {
                            Id = Guid.NewGuid(),
                            TaskId = task.Id,
                            VolumeId = task.VolumeId,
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

                if (outcome.ExcludedVolume is not null)
                {
                    excludedVolumes.Add(outcome.ExcludedVolume);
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
        pg.ConstraintName is "IX_TaskRuns_ActiveVolumeId" or "IX_TaskRuns_ActiveTaskId";

    private readonly record struct ClaimAttemptResult(ClaimedTaskRun? ClaimedRun, string? ExcludedVolume)
    {
        public static ClaimAttemptResult NoneAvailable => default;
        public static ClaimAttemptResult Claimed(ClaimedTaskRun run) => new(run, null);
        public static ClaimAttemptResult SkipVolume(string volumeId) => new(null, volumeId);
    }
}
