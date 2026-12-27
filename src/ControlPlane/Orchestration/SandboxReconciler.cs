using ControlPlane.Data;
using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace ControlPlane.Orchestration;

public sealed record ReconcileSummary(
    int ReconciledRuns,
    int CleanedOrphanPods);

/// <summary>
/// Reconciles active <see cref="TaskRun"/> records in PostgreSQL against actual Kubernetes Pods
/// in <c>agent-sandboxes</c> so crashed, OOMKilled, evicted, missing, or timed-out pods never
/// leave tasks stuck in <see cref="AgentTaskStatus.Running"/>.
/// </summary>
public sealed class SandboxReconciler(
    IDbContextFactory<ControlPlaneDbContext> dbContextFactory,
    ISandboxOrchestrator orchestrator,
    IOptions<SandboxOrchestrationOptions> optionsAccessor,
    ILogger<SandboxReconciler> logger,
    TimeProvider? timeProvider = null)
{
    private static readonly RunStatus[] TerminalStatuses =
        [RunStatus.Completed, RunStatus.Failed, RunStatus.Cancelled, RunStatus.TimedOut];

    private readonly IDbContextFactory<ControlPlaneDbContext> _dbContextFactory =
        dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
    private readonly ISandboxOrchestrator _orchestrator =
        orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
    private readonly SandboxOrchestrationOptions _options =
        (optionsAccessor ?? throw new ArgumentNullException(nameof(optionsAccessor))).Value;
    private readonly ILogger<SandboxReconciler> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<ReconcileSummary> ReconcileOnceAsync(CancellationToken cancellationToken = default)
    {
        var pods = await _orchestrator.ListManagedPodsAsync(cancellationToken).ConfigureAwait(false);
        var podsByRunId = pods
            .Where(p => p.RunId.HasValue)
            .GroupBy(p => p.RunId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var now = _timeProvider.GetUtcNow();
        var reconciledRuns = 0;
        var runsToCleanup = new List<(Guid RunId, string? PodName)>();

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var activeRuns = await db.TaskRuns
            .Include(r => r.Task)
            .Where(r => !TerminalStatuses.Contains(r.Status))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var activeRunIds = new HashSet<Guid>();

        foreach (var run in activeRuns)
        {
            activeRunIds.Add(run.Id);
            podsByRunId.TryGetValue(run.Id, out var pod);

            var action = EvaluateRun(run, pod, now);
            if (action is null)
            {
                continue;
            }

            run.Status = action.TargetStatus;
            run.Outcome = action.Outcome;
            run.ErrorCode = action.ErrorCode;
            run.ErrorMessage = action.ErrorMessage;
            run.Summary = action.ErrorMessage;
            run.CompletedAt = now;

            if (run.Task is not null && run.Task.Status == AgentTaskStatus.Running)
            {
                run.Task.Status = action.TargetStatus == RunStatus.Cancelled
                    ? AgentTaskStatus.Cancelled
                    : AgentTaskStatus.Failed;
                run.Task.UpdatedAt = now;
            }

            reconciledRuns++;
            runsToCleanup.Add((run.Id, pod?.PodName ?? run.PodName));

            _logger.LogWarning(
                "Reconciled run {RunId} (task {TaskId}) -> {Status} ({ErrorCode}): {ErrorMessage}",
                run.Id,
                run.TaskId,
                action.TargetStatus,
                action.ErrorCode,
                action.ErrorMessage);
        }

        if (reconciledRuns > 0)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var (runId, podName) in runsToCleanup)
        {
            await _orchestrator.CleanupRunAsync(runId, podName, cancellationToken).ConfigureAwait(false);
        }

        // Clean up any leftover pods in the cluster whose run is already terminal or missing from DB.
        var cleanedOrphans = 0;
        foreach (var pod in pods)
        {
            if (pod.IsDeleting || !pod.RunId.HasValue || activeRunIds.Contains(pod.RunId.Value))
            {
                continue;
            }

            _logger.LogInformation(
                "Cleaning up orphan/terminal sandbox Pod '{PodName}' for run {RunId}",
                pod.PodName,
                pod.RunId.Value);

            await _orchestrator.CleanupRunAsync(pod.RunId.Value, pod.PodName, cancellationToken).ConfigureAwait(false);
            cleanedOrphans++;
        }

        return new ReconcileSummary(reconciledRuns, cleanedOrphans);
    }

    private ReconcileAction? EvaluateRun(TaskRun run, SandboxPodObservedState? pod, DateTimeOffset now)
    {
        if (pod is null)
        {
            if (!string.IsNullOrWhiteSpace(run.PodName))
            {
                return new ReconcileAction(
                    RunStatus.Failed,
                    RunOutcome.Failed,
                    "POD_MISSING",
                    $"Sandbox pod '{run.PodName}' disappeared from cluster while run was '{run.Status}'.");
            }

            if (now - run.StartedAt > _options.PodStartupTimeout)
            {
                return new ReconcileAction(
                    RunStatus.TimedOut,
                    RunOutcome.TimedOut,
                    "POD_STARTUP_TIMEOUT",
                    $"Sandbox pod was not created within {_options.PodStartupTimeout.TotalSeconds:0}s.");
            }

            return null;
        }

        if (string.Equals(pod.Phase, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            var reason = string.IsNullOrWhiteSpace(pod.TerminationReason) ? "POD_FAILED" : pod.TerminationReason;
            var exitInfo = pod.ExitCode.HasValue ? $" (exit code {pod.ExitCode.Value})" : string.Empty;
            return new ReconcileAction(
                RunStatus.Failed,
                RunOutcome.Failed,
                reason,
                $"Sandbox pod '{pod.PodName}' failed: {reason}{exitInfo}.");
        }

        if (string.Equals(pod.Phase, "Succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return new ReconcileAction(
                RunStatus.Failed,
                RunOutcome.Failed,
                "POD_EXITED_WITHOUT_COMPLETION",
                $"Sandbox pod '{pod.PodName}' exited with Succeeded without reporting a terminal completion event.");
        }

        if (run.LastHeartbeatAt.HasValue)
        {
            if (now - run.LastHeartbeatAt.Value > _options.ZombieTimeout)
            {
                return new ReconcileAction(
                    RunStatus.TimedOut,
                    RunOutcome.TimedOut,
                    "HEARTBEAT_TIMEOUT",
                    $"No heartbeat received from pod '{pod.PodName}' for more than {_options.ZombieTimeout.TotalSeconds:0}s.");
            }
        }
        else if (now - run.StartedAt > _options.PodStartupTimeout)
        {
            return new ReconcileAction(
                RunStatus.TimedOut,
                RunOutcome.TimedOut,
                "POD_STARTUP_TIMEOUT",
                $"Pod '{pod.PodName}' did not become ready within {_options.PodStartupTimeout.TotalSeconds:0}s.");
        }

        return null;
    }

    private sealed record ReconcileAction(
        RunStatus TargetStatus,
        RunOutcome Outcome,
        string ErrorCode,
        string ErrorMessage);
}

public sealed class SandboxReconcilerHostedService(
    SandboxReconciler reconciler,
    IOptions<SandboxOrchestrationOptions> optionsAccessor,
    ILogger<SandboxReconcilerHostedService> logger) : BackgroundService
{
    private readonly SandboxOrchestrationOptions _options = optionsAccessor.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.ReconcilerEnabled)
        {
            logger.LogInformation("Sandbox reconciler is disabled by configuration.");
            return;
        }

        logger.LogInformation(
            "Sandbox reconciler started (interval={Interval}s).",
            _options.ReconcileInterval.TotalSeconds);

        using var timer = new PeriodicTimer(_options.ReconcileInterval);

        // Run an immediate reconciliation pass on startup (covers ControlPlane restarts).
        await RunPassSafelyAsync(stoppingToken).ConfigureAwait(false);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await RunPassSafelyAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task RunPassSafelyAsync(CancellationToken stoppingToken)
    {
        try
        {
            await reconciler.ReconcileOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Sandbox reconciliation pass failed; will retry on next tick.");
        }
    }
}
