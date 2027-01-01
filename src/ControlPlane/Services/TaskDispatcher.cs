using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Data.UnitOfWork;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Services;

public sealed class TaskDispatcherOptions
{
    public const string SectionName = "Dispatcher";

    public bool Enabled { get; set; } = true;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
    public string WorkerId { get; set; } = $"cp-{Environment.MachineName}";
}

/// <summary>
/// Claims Pending tasks from PostgreSQL and starts their sandboxes via <see cref="ISandboxService"/>.
/// </summary>
public sealed class TaskDispatcher(
    ITaskQueueService taskQueueService,
    IUnitOfWorkFactory<IControlPlaneUnitOfWork> unitOfWorkFactory,
    ISandboxService sandboxService,
    IOptions<TaskDispatcherOptions> optionsAccessor,
    ILogger<TaskDispatcher> logger)
{
    private readonly TaskDispatcherOptions _options = optionsAccessor.Value;

    public async Task<SandboxSession?> DispatchOnceAsync(CancellationToken cancellationToken = default)
    {
        var claimed = await taskQueueService.TryClaimNextTaskAsync(_options.WorkerId, cancellationToken).ConfigureAwait(false);
        if (claimed is null)
        {
            return null;
        }

        var (task, run) = claimed;

        try
        {
            var session = await sandboxService.StartAsync(
                new SandboxStartRequest(
                    AgentTaskId: task.Id,
                    TaskRunId: run.Id,
                    VolumeId: task.VolumeId,
                    RepositoryUrl: task.RepositoryUrl,
                    HarnessType: run.HarnessType),
                cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "Dispatched task {TaskId} run {RunId} -> sandbox '{SandboxId}' on volume '{VolumeId}' (hasGhToken={HasGhToken})",
                task.Id,
                run.Id,
                session.SandboxId,
                session.VolumeId,
                session.HasGitHubToken);

            return session;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to start sandbox for task {TaskId} run {RunId}", task.Id, run.Id);
            await MarkStartFailedAsync(task.Id, run.Id, ex.Message).ConfigureAwait(false);
            await TryStopSandboxAsync(run.Id).ConfigureAwait(false);

            if (ex is OperationCanceledException)
            {
                throw;
            }

            return null;
        }
    }

    private async Task TryStopSandboxAsync(Guid runId)
    {
        try
        {
            await sandboxService.StopAsync(runId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception cleanupEx)
        {
            logger.LogWarning(cleanupEx, "Failed to clean up after sandbox start error for run {RunId}", runId);
        }
    }

    private async Task MarkStartFailedAsync(Guid taskId, Guid runId, string errorMessage)
    {
        try
        {
            await unitOfWorkFactory.ExecuteAsync(
                async uow =>
                {
                    var now = DateTimeOffset.UtcNow;

                    await uow.TaskRuns
                        .MarkFailedAsync(runId, "SANDBOX_START_FAILED", errorMessage, now, CancellationToken.None)
                        .ConfigureAwait(false);

                    await uow.AgentTasks
                        .UpdateStatusIfInAsync(
                            taskId,
                            [AgentTaskStatus.Running],
                            AgentTaskStatus.Failed,
                            now,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to mark run {RunId} as SANDBOX_START_FAILED in DB.", runId);
        }
    }
}

public sealed class TaskDispatcherHostedService(
    TaskDispatcher dispatcher,
    IOptions<TaskDispatcherOptions> optionsAccessor,
    ILogger<TaskDispatcherHostedService> logger) : BackgroundService
{
    private readonly TaskDispatcherOptions _options = optionsAccessor.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogInformation("TaskDispatcher is disabled by configuration.");
            return;
        }

        logger.LogInformation("TaskDispatcher started (poll={PollMs}ms).", _options.PollInterval.TotalMilliseconds);
        using var timer = new PeriodicTimer(_options.PollInterval);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested &&
                       await dispatcher.DispatchOnceAsync(stoppingToken).ConfigureAwait(false) is not null)
                {
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "TaskDispatcher loop error; will retry on next tick.");
            }
        }
    }
}
