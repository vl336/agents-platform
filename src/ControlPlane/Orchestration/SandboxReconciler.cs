using System.Collections.Concurrent;
using ControlPlane.Data.Entities;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.RunnerChannel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace ControlPlane.Orchestration;

public sealed record ReconcileSummary(
    int ReconciledRuns,
    int CleanedOrphanSandboxes);

/// <summary>
/// Reconciles active <see cref="TaskRun"/> records in PostgreSQL against actual managed sandboxes
/// via <see cref="ISandboxOrchestrator"/> so crashed, OOMKilled, evicted, missing, or timed-out
/// sandboxes never leave tasks stuck in <see cref="AgentTaskStatus.Running"/> or <see cref="AgentTaskStatus.WaitingForUser"/>.
/// </summary>
public sealed class SandboxReconciler(
    IUnitOfWorkFactory<IControlPlaneUnitOfWork> unitOfWorkFactory,
    ISandboxOrchestrator orchestrator,
    IOptions<SandboxOrchestrationOptions> optionsAccessor,
    ILogger<SandboxReconciler> logger,
    TimeProvider? timeProvider = null,
    IRunnerCommandDispatcher? connectionRegistry = null)
{
    private static readonly HashSet<string> FatalWaitingReasons = new(
        ["InvalidImageName", "CreateContainerConfigError", "ErrImageNeverPull"],
        StringComparer.OrdinalIgnoreCase);

    private readonly IUnitOfWorkFactory<IControlPlaneUnitOfWork> _unitOfWorkFactory =
        unitOfWorkFactory ?? throw new ArgumentNullException(nameof(unitOfWorkFactory));
    private readonly ISandboxOrchestrator _orchestrator =
        orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
    private readonly SandboxOrchestrationOptions _options =
        (optionsAccessor ?? throw new ArgumentNullException(nameof(optionsAccessor))).Value;
    private readonly ILogger<SandboxReconciler> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly IRunnerCommandDispatcher? _connectionRegistry = connectionRegistry;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _cancellingObservedAt = new();

    public async Task<ReconcileSummary> ReconcileOnceAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();

        // Read active runs BEFORE listing sandboxes so a newly created sandbox + run committed concurrently
        // is never falsely flagged as POD_MISSING.
        var activeRuns = await _unitOfWorkFactory.ExecuteReadOnlyAsync(
            uow => uow.TaskRuns.GetAllActiveAsync(cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var sandboxes = await _orchestrator.ListManagedSandboxesAsync(cancellationToken).ConfigureAwait(false);
        var sandboxesByRunId = sandboxes
            .Where(s => s.RunId.HasValue)
            .GroupBy(s => s.RunId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var activeRunIds = new HashSet<Guid>(activeRuns.Select(r => r.Id));
        var reconciledRuns = 0;
        var runsToCleanup = new List<(Guid RunId, string? SandboxId)>();

        foreach (var run in activeRuns)
        {
            sandboxesByRunId.TryGetValue(run.Id, out var sandbox);
            var action = EvaluateRun(run, sandbox, now);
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
            runsToCleanup.Add((run.Id, sandbox?.SandboxId ?? run.SandboxId));
            _cancellingObservedAt.TryRemove(run.Id, out _);

            _connectionRegistry?.CloseRun(run.Id, abortActiveConnection: true);

            _logger.LogWarning(
                "Reconciled run {RunId} (task {TaskId}) -> {Status} ({ErrorCode}): {ErrorMessage}",
                run.Id,
                run.TaskId,
                action.TargetStatus,
                action.ErrorCode,
                action.ErrorMessage);
        }

        foreach (var (runId, sandboxId) in runsToCleanup)
        {
            await TryCleanupRunAsync(runId, sandboxId, cancellationToken).ConfigureAwait(false);
        }

        // Clean up leftover sandboxes whose run is already terminal or missing from DB
        // (respecting OrphanPodGracePeriod so brand-new sandboxes still committing in DB are never killed).
        var cleanedOrphans = 0;
        foreach (var sandbox in sandboxes)
        {
            if (sandbox.IsDeleting || !sandbox.RunId.HasValue || activeRunIds.Contains(sandbox.RunId.Value))
            {
                continue;
            }

            if (sandbox.CreatedAt.HasValue && now - sandbox.CreatedAt.Value < _options.OrphanPodGracePeriod)
            {
                continue;
            }

            _logger.LogInformation(
                "Cleaning up orphan/terminal sandbox '{SandboxId}' for run {RunId}",
                sandbox.SandboxId,
                sandbox.RunId.Value);

            if (await TryCleanupRunAsync(sandbox.RunId.Value, sandbox.SandboxId, cancellationToken).ConfigureAwait(false))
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
        return await _unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                // Guard with !TerminalStatuses so a concurrent SignalR completion is never overwritten.
                var affected = await uow.TaskRuns
                    .TryMarkTerminalIfActiveAsync(
                        run.Id,
                        action.TargetStatus,
                        action.Outcome,
                        action.ErrorCode,
                        action.ErrorMessage,
                        now,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (affected == 0)
                {
                    return false;
                }

                var targetTaskStatus = action.TargetStatus == RunStatus.Cancelled
                    ? AgentTaskStatus.Cancelled
                    : AgentTaskStatus.Failed;

                await uow.AgentTasks
                    .UpdateStatusIfInAsync(
                        run.TaskId,
                        [AgentTaskStatus.Running, AgentTaskStatus.WaitingForUser],
                        targetTaskStatus,
                        now,
                        cancellationToken)
                    .ConfigureAwait(false);

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryCleanupRunAsync(Guid runId, string? sandboxId, CancellationToken cancellationToken)
    {
        try
        {
            await _orchestrator.CleanupRunAsync(runId, sandboxId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to clean up sandbox run {RunId} (sandbox '{SandboxId}').", runId, sandboxId);
            return false;
        }
    }

    private ReconcileAction? EvaluateRun(TaskRun run, SandboxObservedState? sandbox, DateTimeOffset now)
    {
        var isCancelling = run.Status == RunStatus.Cancelling;

        if (sandbox is null)
        {
            if (isCancelling)
            {
                return new ReconcileAction(
                    RunStatus.Cancelled,
                    RunOutcome.Cancelled,
                    "CANCELLED",
                    "Sandbox terminated while cancelling.");
            }

            if (!string.IsNullOrWhiteSpace(run.SandboxId))
            {
                if (now - run.StartedAt < _options.MissingPodGracePeriod)
                {
                    return null;
                }

                return new ReconcileAction(
                    RunStatus.Failed,
                    RunOutcome.Failed,
                    "POD_MISSING",
                    $"Sandbox '{run.SandboxId}' disappeared while run was '{run.Status}'.");
            }

            if (now - run.StartedAt > _options.PodStartupTimeout)
            {
                return new ReconcileAction(
                    RunStatus.TimedOut,
                    RunOutcome.TimedOut,
                    "POD_STARTUP_TIMEOUT",
                    $"Sandbox was not created within {_options.PodStartupTimeout.TotalSeconds:0}s.");
            }

            return null;
        }

        if (string.Equals(sandbox.Phase, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            if (isCancelling)
            {
                return new ReconcileAction(
                    RunStatus.Cancelled,
                    RunOutcome.Cancelled,
                    "CANCELLED",
                    $"Sandbox '{sandbox.SandboxId}' exited during cancellation.");
            }

            var reason = string.IsNullOrWhiteSpace(sandbox.TerminationReason) ? "POD_FAILED" : sandbox.TerminationReason;
            var exitInfo = sandbox.ExitCode.HasValue ? $" (exit code {sandbox.ExitCode.Value})" : string.Empty;
            return new ReconcileAction(
                RunStatus.Failed,
                RunOutcome.Failed,
                reason,
                $"Sandbox '{sandbox.SandboxId}' failed: {reason}{exitInfo}.");
        }

        if (string.Equals(sandbox.Phase, "Succeeded", StringComparison.OrdinalIgnoreCase))
        {
            if (isCancelling)
            {
                return new ReconcileAction(
                    RunStatus.Cancelled,
                    RunOutcome.Cancelled,
                    "CANCELLED",
                    $"Sandbox '{sandbox.SandboxId}' exited cleanly during cancellation.");
            }

            return new ReconcileAction(
                RunStatus.Failed,
                RunOutcome.Failed,
                "POD_EXITED_WITHOUT_COMPLETION",
                $"Sandbox '{sandbox.SandboxId}' exited with Succeeded without reporting a terminal completion event.");
        }

        if (!string.IsNullOrWhiteSpace(sandbox.WaitingReason) && FatalWaitingReasons.Contains(sandbox.WaitingReason))
        {
            var detail = string.IsNullOrWhiteSpace(sandbox.WaitingMessage) ? string.Empty : $": {sandbox.WaitingMessage}";
            return new ReconcileAction(
                RunStatus.Failed,
                RunOutcome.Failed,
                sandbox.WaitingReason,
                $"Sandbox '{sandbox.SandboxId}' cannot start ({sandbox.WaitingReason}){detail}");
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
                    $"Sandbox '{sandbox.SandboxId}' did not terminate within {_options.CancelGracePeriod.TotalSeconds:0}s cancellation grace period.");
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
                    $"No heartbeat received from sandbox '{sandbox.SandboxId}' for more than {_options.ZombieTimeout.TotalSeconds:0}s.");
            }
        }
        else if (now - run.StartedAt > _options.PodStartupTimeout)
        {
            var waitingDetail = string.IsNullOrWhiteSpace(sandbox.WaitingReason)
                ? string.Empty
                : $" (waiting: {sandbox.WaitingReason})";
            return new ReconcileAction(
                RunStatus.TimedOut,
                RunOutcome.TimedOut,
                "POD_STARTUP_TIMEOUT",
                $"Sandbox '{sandbox.SandboxId}' did not become ready within {_options.PodStartupTimeout.TotalSeconds:0}s{waitingDetail}.");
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
