using System.Collections.Concurrent;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Integrations;
using ControlPlane.RunnerChannel;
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
/// leave tasks stuck in <see cref="AgentTaskStatus.Running"/> or <see cref="AgentTaskStatus.WaitingForUser"/>.
/// </summary>
public sealed class SandboxReconciler(
    IDbContextFactory<ControlPlaneDbContext> dbContextFactory,
    ISandboxOrchestrator orchestrator,
    IOptions<SandboxOrchestrationOptions> optionsAccessor,
    ILogger<SandboxReconciler> logger,
    TimeProvider? timeProvider = null,
    IRunnerTokenService? tokenService = null,
    RunnerConnectionRegistry? connectionRegistry = null,
    IIssueTrackerPublisher? issueTrackerPublisher = null)
{
    private static readonly RunStatus[] TerminalStatuses =
        [RunStatus.Completed, RunStatus.Failed, RunStatus.Cancelled, RunStatus.TimedOut];

    private static readonly HashSet<string> FatalWaitingReasons = new(
        ["InvalidImageName", "CreateContainerConfigError", "ErrImageNeverPull"],
        StringComparer.OrdinalIgnoreCase);

    private readonly IDbContextFactory<ControlPlaneDbContext> _dbContextFactory =
        dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
    private readonly ISandboxOrchestrator _orchestrator =
        orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
    private readonly SandboxOrchestrationOptions _options =
        (optionsAccessor ?? throw new ArgumentNullException(nameof(optionsAccessor))).Value;
    private readonly ILogger<SandboxReconciler> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly IRunnerTokenService? _tokenService = tokenService;
    private readonly RunnerConnectionRegistry? _connectionRegistry = connectionRegistry;
    private readonly IIssueTrackerPublisher? _issueTrackerPublisher = issueTrackerPublisher;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _cancellingObservedAt = new();

    public async Task<ReconcileSummary> ReconcileOnceAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();

        // Read active runs BEFORE listing pods so a newly created pod + run committed concurrently
        // is never falsely flagged as POD_MISSING.
        List<TaskRun> activeRuns;
        await using (var readDb = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            activeRuns = await readDb.TaskRuns
                .AsNoTracking()
                .Where(r => !TerminalStatuses.Contains(r.Status))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var pods = await _orchestrator.ListManagedPodsAsync(cancellationToken).ConfigureAwait(false);
        var podsByRunId = pods
            .Where(p => p.RunId.HasValue)
            .GroupBy(p => p.RunId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var activeRunIds = new HashSet<Guid>(activeRuns.Select(r => r.Id));
        var reconciledRuns = 0;
        var runsToCleanup = new List<(Guid RunId, string? PodName)>();

        foreach (var run in activeRuns)
        {
            podsByRunId.TryGetValue(run.Id, out var pod);
            var action = EvaluateRun(run, pod, now);
            if (action is null)
            {
                continue;
            }

            var updated = await TryTransitionRunAtomicallyAsync(run, action, now, cancellationToken).ConfigureAwait(false);
            if (!updated)
            {
                // Run already reached a terminal state concurrently (e.g., via SignalR RunCompletedEvent).
                continue;
            }

            reconciledRuns++;
            runsToCleanup.Add((run.Id, pod?.PodName ?? run.PodName));
            _cancellingObservedAt.TryRemove(run.Id, out _);

            _tokenService?.Revoke(run.Id);
            _connectionRegistry?.CloseRun(run.Id, abortActiveConnection: true);

            if (_issueTrackerPublisher is not null)
            {
                await TryEnqueueIssueTrackerNotificationAsync(run, action, now, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogWarning(
                "Reconciled run {RunId} (task {TaskId}) -> {Status} ({ErrorCode}): {ErrorMessage}",
                run.Id,
                run.TaskId,
                action.TargetStatus,
                action.ErrorCode,
                action.ErrorMessage);
        }

        foreach (var (runId, podName) in runsToCleanup)
        {
            await TryCleanupRunAsync(runId, podName, cancellationToken).ConfigureAwait(false);
        }

        // Clean up leftover pods in the cluster whose run is already terminal or missing from DB
        // (respecting OrphanPodGracePeriod so brand-new pods still committing in DB are never killed).
        var cleanedOrphans = 0;
        foreach (var pod in pods)
        {
            if (pod.IsDeleting || !pod.RunId.HasValue || activeRunIds.Contains(pod.RunId.Value))
            {
                continue;
            }

            if (pod.CreatedAt.HasValue && now - pod.CreatedAt.Value < _options.OrphanPodGracePeriod)
            {
                continue;
            }

            _logger.LogInformation(
                "Cleaning up orphan/terminal sandbox Pod '{PodName}' for run {RunId}",
                pod.PodName,
                pod.RunId.Value);

            if (await TryCleanupRunAsync(pod.RunId.Value, pod.PodName, cancellationToken).ConfigureAwait(false))
            {
                cleanedOrphans++;
            }
        }

        foreach (var trackedRunId in _cancellingObservedAt.Keys)
        {
            if (!activeRunIds.Contains(trackedRunId))
            {
                _cancellingObservedAt.TryRemove(trackedRunId, out _);
            }
        }

        return new ReconcileSummary(reconciledRuns, cleanedOrphans);
    }

    private async Task<bool> TryTransitionRunAtomicallyAsync(
        TaskRun run,
        ReconcileAction action,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var probeDb = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await _dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                try
                {
                    // Guard with !TerminalStatuses so a concurrent SignalR completion is never overwritten.
                    var affected = await db.TaskRuns
                        .Where(r => r.Id == run.Id && !TerminalStatuses.Contains(r.Status))
                        .ExecuteUpdateAsync(
                            setters => setters
                                .SetProperty(r => r.Status, action.TargetStatus)
                                .SetProperty(r => r.Outcome, action.Outcome)
                                .SetProperty(r => r.ErrorCode, action.ErrorCode)
                                .SetProperty(r => r.ErrorMessage, action.ErrorMessage)
                                .SetProperty(r => r.Summary, action.ErrorMessage)
                                .SetProperty(r => r.CompletedAt, now),
                            ct)
                        .ConfigureAwait(false);

                    if (affected == 0)
                    {
                        await tx.RollbackAsync(ct).ConfigureAwait(false);
                        return false;
                    }

                    var targetTaskStatus = action.TargetStatus == RunStatus.Cancelled
                        ? AgentTaskStatus.Cancelled
                        : AgentTaskStatus.Failed;

                    await db.AgentTasks
                        .Where(t => t.Id == run.TaskId &&
                                    (t.Status == AgentTaskStatus.Running || t.Status == AgentTaskStatus.WaitingForUser))
                        .ExecuteUpdateAsync(
                            setters => setters
                                .SetProperty(t => t.Status, targetTaskStatus)
                                .SetProperty(t => t.UpdatedAt, now),
                            ct)
                        .ConfigureAwait(false);

                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return true;
                }
                catch
                {
                    try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    throw;
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task TryEnqueueIssueTrackerNotificationAsync(
        TaskRun run,
        ReconcileAction action,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var task = await db.AgentTasks
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == run.TaskId, cancellationToken)
                .ConfigureAwait(false);
            if (task is null)
            {
                return;
            }

            var completedRun = new TaskRun
            {
                Id = run.Id,
                TaskId = run.TaskId,
                PodName = run.PodName,
                PvcName = run.PvcName,
                ProxyProfile = run.ProxyProfile,
                HarnessType = run.HarnessType,
                HarnessProfileId = run.HarnessProfileId,
                Status = action.TargetStatus,
                Outcome = action.Outcome,
                ErrorCode = action.ErrorCode,
                ErrorMessage = action.ErrorMessage,
                Summary = action.ErrorMessage,
                StartedAt = run.StartedAt,
                CompletedAt = now
            };

            _issueTrackerPublisher?.EnqueueRunCompleted(task, completedRun, lastAgentMessage: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to enqueue issue tracker notification for reconciled run {RunId}.", run.Id);
        }
    }

    private async Task<bool> TryCleanupRunAsync(Guid runId, string? podName, CancellationToken cancellationToken)
    {
        try
        {
            await _orchestrator.CleanupRunAsync(runId, podName, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to clean up sandbox run {RunId} (pod '{PodName}').", runId, podName);
            return false;
        }
    }

    private ReconcileAction? EvaluateRun(TaskRun run, SandboxPodObservedState? pod, DateTimeOffset now)
    {
        var isCancelling = run.Status == RunStatus.Cancelling;

        if (pod is null)
        {
            if (isCancelling)
            {
                return new ReconcileAction(
                    RunStatus.Cancelled,
                    RunOutcome.Cancelled,
                    "CANCELLED",
                    "Sandbox pod terminated while cancelling.");
            }

            if (!string.IsNullOrWhiteSpace(run.PodName))
            {
                if (now - run.StartedAt < _options.MissingPodGracePeriod)
                {
                    return null;
                }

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
            if (isCancelling)
            {
                return new ReconcileAction(
                    RunStatus.Cancelled,
                    RunOutcome.Cancelled,
                    "CANCELLED",
                    $"Sandbox pod '{pod.PodName}' exited during cancellation.");
            }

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
            if (isCancelling)
            {
                return new ReconcileAction(
                    RunStatus.Cancelled,
                    RunOutcome.Cancelled,
                    "CANCELLED",
                    $"Sandbox pod '{pod.PodName}' exited cleanly during cancellation.");
            }

            return new ReconcileAction(
                RunStatus.Failed,
                RunOutcome.Failed,
                "POD_EXITED_WITHOUT_COMPLETION",
                $"Sandbox pod '{pod.PodName}' exited with Succeeded without reporting a terminal completion event.");
        }

        if (!string.IsNullOrWhiteSpace(pod.WaitingReason) && FatalWaitingReasons.Contains(pod.WaitingReason))
        {
            var detail = string.IsNullOrWhiteSpace(pod.WaitingMessage) ? string.Empty : $": {pod.WaitingMessage}";
            return new ReconcileAction(
                RunStatus.Failed,
                RunOutcome.Failed,
                pod.WaitingReason,
                $"Sandbox pod '{pod.PodName}' cannot start ({pod.WaitingReason}){detail}");
        }

        if (isCancelling)
        {
            var cancelObservedAt = _cancellingObservedAt.GetOrAdd(run.Id, _ => now);
            if (now - cancelObservedAt >= _options.CancelGracePeriod)
            {
                return new ReconcileAction(
                    RunStatus.Cancelled,
                    RunOutcome.Cancelled,
                    "CANCEL_GRACE_EXPIRED",
                    $"Sandbox pod '{pod.PodName}' did not terminate within {_options.CancelGracePeriod.TotalSeconds:0}s cancellation grace period.");
            }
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
            var waitingDetail = string.IsNullOrWhiteSpace(pod.WaitingReason)
                ? string.Empty
                : $" (waiting: {pod.WaitingReason})";
            return new ReconcileAction(
                RunStatus.TimedOut,
                RunOutcome.TimedOut,
                "POD_STARTUP_TIMEOUT",
                $"Pod '{pod.PodName}' did not become ready within {_options.PodStartupTimeout.TotalSeconds:0}s{waitingDetail}.");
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
