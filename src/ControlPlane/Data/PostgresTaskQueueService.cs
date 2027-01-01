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
    /// <c>FOR UPDATE SKIP LOCKED</c> and active-run partial unique indexes, guaranteeing that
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
            string? candidateVolumeId = null;

            try
            {
                return await unitOfWorkFactory.ExecuteAsync(
                    async uow =>
                    {
                        candidateVolumeId = null;

                        var task = await uow.AgentTasks
                            .TryLockNextClaimableAsync(excludedVolumes, cancellationToken)
                            .ConfigureAwait(false);

                        if (task is null)
                        {
                            return (ClaimedTaskRun?)null;
                        }

                        candidateVolumeId = task.VolumeId;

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
                        return new ClaimedTaskRun(task, run);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (TryGetActiveRunUniqueConstraint(ex, out var constraintName))
            {
                // Contention race caught by DB unique partial index; skip occupied volume and retry next candidate.
                if (constraintName == "IX_TaskRuns_ActiveVolumeId" &&
                    !string.IsNullOrWhiteSpace(candidateVolumeId) &&
                    !excludedVolumes.Contains(candidateVolumeId, StringComparer.Ordinal))
                {
                    excludedVolumes.Add(candidateVolumeId);
                }
            }
        }

        return null;
    }

    private static bool TryGetActiveRunUniqueConstraint(DbUpdateException ex, out string? constraintName)
    {
        if (ex.InnerException is PostgresException pg &&
            pg.SqlState == PostgresErrorCodes.UniqueViolation &&
            pg.ConstraintName is "IX_TaskRuns_ActiveVolumeId" or "IX_TaskRuns_ActiveTaskId")
        {
            constraintName = pg.ConstraintName;
            return true;
        }

        constraintName = null;
        return false;
    }
}
