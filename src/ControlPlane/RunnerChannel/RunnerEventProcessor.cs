using System.Text.Json;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Orchestration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

/// <summary>
/// Processes incoming <see cref="IRunnerEvent"/> messages from <see cref="RunnerHub"/>,
/// enforcing ADR-002 invariants (EventId idempotency, strict Sequence ordering, RunStatus
/// state machine, PostgreSQL persistence, StartTaskCommand dispatch, and post-completion cleanup).
/// </summary>
public sealed class RunnerEventProcessor(
    IDbContextFactory<ControlPlaneDbContext> dbContextFactory,
    RunnerConnectionRegistry connectionRegistry,
    IRunnerTokenService tokenService,
    ISandboxOrchestrator sandboxOrchestrator,
    ILogger<RunnerEventProcessor> logger,
    TimeProvider? timeProvider = null)
{
    private static readonly JsonSerializerOptions MetadataJsonOptions = CreateMetadataJsonOptions();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<EventAck> ProcessEventAsync(
        RunnerTokenClaims claims,
        IRunnerEvent evt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(evt);

        // CRITICAL ADR-002 §2 invariant: never trust payload RunId / PodName without matching token claims.
        if (evt.RunId != claims.RunId)
        {
            logger.LogWarning(
                "SECURITY: Runner token sub={TokenRunId} attempted to send {EventType} for RunId={PayloadRunId}",
                claims.RunId,
                evt.GetType().Name,
                evt.RunId);
            return new EventAck(evt.EventId, evt.Sequence, Accepted: false, Duplicate: false, LastCommittedSequence: 0, EventRejectCode.Unauthorized, "Token sub does not match event RunId.");
        }

        if (evt is PodReadyEvent readyEvt &&
            !string.Equals(readyEvt.PodName, claims.PodName, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "SECURITY: Runner token pod={TokenPod} attempted PodReadyEvent for PodName={PayloadPod} (RunId={RunId})",
                claims.PodName,
                readyEvt.PodName,
                claims.RunId);
            return new EventAck(evt.EventId, evt.Sequence, Accepted: false, Duplicate: false, LastCommittedSequence: 0, EventRejectCode.Unauthorized, "Token pod does not match PodReadyEvent.PodName.");
        }

        if (evt is PodReadyEvent readyVersionEvt && !IsCompatibleProtocolVersion(readyVersionEvt.ProtocolVersion))
        {
            return new EventAck(
                evt.EventId,
                evt.Sequence,
                Accepted: false,
                Duplicate: false,
                LastCommittedSequence: 0,
                EventRejectCode.ProtocolVersionMismatch,
                $"Incompatible protocol version '{readyVersionEvt.ProtocolVersion}'; expected major version of '{ProtocolConstants.ProtocolVersion}'.");
        }

        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        StartTaskCommand? startTaskToSend = null;
        string? podNameToCleanup = null;
        var markTerminal = false;

        var ack = await strategy.ExecuteAsync(
            async ct =>
            {
                startTaskToSend = null;
                podNameToCleanup = null;
                markTerminal = false;

                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                try
                {
                    // Lock the TaskRun row FOR UPDATE to serialize concurrent events for the same RunId.
                    var run = await db.TaskRuns
                        .FromSqlInterpolated($"SELECT * FROM \"TaskRuns\" WHERE \"Id\" = {claims.RunId} FOR UPDATE")
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (run is null)
                    {
                        await TryRollbackAsync(tx).ConfigureAwait(false);
                        return new EventAck(evt.EventId, evt.Sequence, Accepted: false, Duplicate: false, LastCommittedSequence: 0, EventRejectCode.Unauthorized, "Run not found.");
                    }

                    // 1. Idempotency check by EventId (valid even in terminal grace period).
                    var isDuplicate = await db.TaskMessages
                        .AnyAsync(m => m.EventId == evt.EventId, ct)
                        .ConfigureAwait(false);
                    if (isDuplicate)
                    {
                        await TryRollbackAsync(tx).ConfigureAwait(false);
                        return new EventAck(evt.EventId, evt.Sequence, Accepted: true, Duplicate: true, LastCommittedSequence: run.LastSequence);
                    }

                    // 2. Reject new events on terminal runs.
                    if (run.Status.IsTerminal())
                    {
                        await TryRollbackAsync(tx).ConfigureAwait(false);
                        return new EventAck(
                            evt.EventId,
                            evt.Sequence,
                            Accepted: false,
                            Duplicate: false,
                            LastCommittedSequence: run.LastSequence,
                            EventRejectCode.RunAlreadyTerminal,
                            $"Run is already in terminal status '{run.Status}'.");
                    }

                    // 3. Strict monotonic sequence check.
                    if (evt.Sequence <= run.LastSequence)
                    {
                        await TryRollbackAsync(tx).ConfigureAwait(false);
                        return new EventAck(
                            evt.EventId,
                            evt.Sequence,
                            Accepted: false,
                            Duplicate: false,
                            LastCommittedSequence: run.LastSequence,
                            EventRejectCode.SequenceConflict,
                            $"Sequence {evt.Sequence} conflicts with LastCommittedSequence {run.LastSequence}.");
                    }

                    if (evt.Sequence > run.LastSequence + 1)
                    {
                        await TryRollbackAsync(tx).ConfigureAwait(false);
                        return new EventAck(
                            evt.EventId,
                            evt.Sequence,
                            Accepted: false,
                            Duplicate: false,
                            LastCommittedSequence: run.LastSequence,
                            EventRejectCode.SequenceGap,
                            $"Expected sequence {run.LastSequence + 1}, got {evt.Sequence}.");
                    }

                    var task = await db.AgentTasks
                        .FirstOrDefaultAsync(t => t.Id == run.TaskId, ct)
                        .ConfigureAwait(false);

                    var now = _timeProvider.GetUtcNow();
                    var reject = ApplyEventToEntities(db, run, task, evt, now, out var message);
                    if (reject is not null)
                    {
                        await TryRollbackAsync(tx).ConfigureAwait(false);
                        return reject;
                    }

                    run.LastSequence = evt.Sequence;
                    run.LastHeartbeatAt = now;
                    if (message is not null)
                    {
                        db.TaskMessages.Add(message);
                    }

                    if (evt is PodReadyEvent && task is not null && !connectionRegistry.HasSentStartTask(run.Id))
                    {
                        var proxyProfile = await db.ProxyProfiles
                            .AsNoTracking()
                            .FirstOrDefaultAsync(p => p.Name == run.ProxyProfile, ct)
                            .ConfigureAwait(false);

                        startTaskToSend = new StartTaskCommand(
                            CommandId: Guid.NewGuid(),
                            RunId: run.Id,
                            TaskId: task.Id,
                            RepositoryUrl: task.RepositoryUrl,
                            BranchName: task.BranchName,
                            Prompt: task.Prompt,
                            HarnessType: run.HarnessType,
                            ProxyProfile: run.ProxyProfile,
                            IssuedAt: now,
                            ExpectedExitIp: proxyProfile?.ExpectedExitIp,
                            ExpectedExitCidr: proxyProfile?.ExpectedExitCidr);
                    }

                    if (evt is RunCompletedEvent)
                    {
                        markTerminal = true;
                        podNameToCleanup = run.PodName;
                    }

                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);

                    return new EventAck(evt.EventId, evt.Sequence, Accepted: true, Duplicate: false, LastCommittedSequence: run.LastSequence);
                }
                catch
                {
                    await TryRollbackAsync(tx).ConfigureAwait(false);
                    throw;
                }
            },
            cancellationToken).ConfigureAwait(false);

        if (ack.Accepted && !ack.Duplicate)
        {
            if (startTaskToSend is not null)
            {
                connectionRegistry.MarkStartTaskIssued(claims.RunId);
                await connectionRegistry.EnqueueAndSendAsync(claims.RunId, startTaskToSend, cancellationToken).ConfigureAwait(false);
            }

            if (markTerminal)
            {
                tokenService.MarkTerminal(claims.RunId);
                connectionRegistry.ClearRun(claims.RunId);

                try
                {
                    await sandboxOrchestrator.CleanupRunAsync(claims.RunId, podNameToCleanup, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Post-completion cleanup failed for run {RunId}; reconciler will retry.", claims.RunId);
                }
            }
        }

        return ack;
    }

    public async Task<HeartbeatAck> ProcessHeartbeatAsync(
        RunnerTokenClaims claims,
        HeartbeatMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(message);

        if (message.RunId != claims.RunId)
        {
            throw new UnauthorizedAccessException("Token sub does not match HeartbeatMessage.RunId.");
        }

        var now = _timeProvider.GetUtcNow();
        long lastCommittedSequence = 0;

        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                var run = await db.TaskRuns.FirstOrDefaultAsync(r => r.Id == claims.RunId, ct).ConfigureAwait(false);
                if (run is not null)
                {
                    lastCommittedSequence = run.LastSequence;
                    if (!run.Status.IsTerminal())
                    {
                        run.LastHeartbeatAt = now;
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);

        var cancelRequested = connectionRegistry.IsCancelRequested(claims.RunId);
        var refreshedToken = tokenService.TryRotateIfNeeded(claims);

        return new HeartbeatAck(
            ServerTime: now,
            CancelRequested: cancelRequested,
            LastCommittedSequence: lastCommittedSequence,
            RefreshedToken: refreshedToken);
    }

    private static EventAck? ApplyEventToEntities(
        ControlPlaneDbContext db,
        TaskRun run,
        AgentTask? task,
        IRunnerEvent evt,
        DateTimeOffset now,
        out TaskMessage? message)
    {
        message = null;

        switch (evt)
        {
            case PodReadyEvent ready:
                message = new TaskMessage
                {
                    Id = Guid.NewGuid(),
                    TaskId = run.TaskId,
                    RunId = run.Id,
                    Kind = TaskMessageKind.SystemEvent,
                    Sequence = ready.Sequence,
                    EventId = ready.EventId,
                    Content = $"Pod '{ready.PodName}' ready (runner {ready.RunnerVersion}, protocol {ready.ProtocolVersion}).",
                    MetadataJson = JsonSerializer.Serialize(new { ready.PodName, ready.RunnerVersion, ready.ProtocolVersion }, MetadataJsonOptions),
                    CreatedAt = ready.Timestamp
                };
                return null;

            case RunStatusChangedEvent statusChanged:
                if (statusChanged.Status.IsTerminal() || !IsValidTransition(run.Status, statusChanged.Status))
                {
                    return new EventAck(
                        statusChanged.EventId,
                        statusChanged.Sequence,
                        Accepted: false,
                        Duplicate: false,
                        LastCommittedSequence: run.LastSequence,
                        EventRejectCode.InvalidTransition,
                        $"Invalid status transition '{run.Status}' -> '{statusChanged.Status}'.");
                }

                run.Status = statusChanged.Status;
                if (task is not null)
                {
                    task.Status = statusChanged.Status is RunStatus.WaitingForAuth or RunStatus.WaitingForInput
                        ? AgentTaskStatus.WaitingForUser
                        : AgentTaskStatus.Running;
                    task.UpdatedAt = now;
                }

                message = new TaskMessage
                {
                    Id = Guid.NewGuid(),
                    TaskId = run.TaskId,
                    RunId = run.Id,
                    Kind = TaskMessageKind.StatusChange,
                    Sequence = statusChanged.Sequence,
                    EventId = statusChanged.EventId,
                    Content = statusChanged.Message ?? $"Status changed to {statusChanged.Status}.",
                    MetadataJson = JsonSerializer.Serialize(new { statusChanged.Status, statusChanged.PreviousStatus }, MetadataJsonOptions),
                    CreatedAt = statusChanged.Timestamp
                };
                return null;

            case RunLogEvent logEvt:
                message = new TaskMessage
                {
                    Id = Guid.NewGuid(),
                    TaskId = run.TaskId,
                    RunId = run.Id,
                    Kind = TaskMessageKind.Log,
                    Sequence = logEvt.Sequence,
                    EventId = logEvt.EventId,
                    Content = logEvt.Text,
                    MetadataJson = JsonSerializer.Serialize(new { logEvt.Level, logEvt.Source }, MetadataJsonOptions),
                    CreatedAt = logEvt.Timestamp
                };
                return null;

            case AgentMessageEvent agentMsg:
                message = new TaskMessage
                {
                    Id = Guid.NewGuid(),
                    TaskId = run.TaskId,
                    RunId = run.Id,
                    Kind = TaskMessageKind.AgentMessage,
                    Sequence = agentMsg.Sequence,
                    EventId = agentMsg.EventId,
                    Content = agentMsg.Content,
                    MetadataJson = JsonSerializer.Serialize(new { agentMsg.MessageId, agentMsg.IsFinal }, MetadataJsonOptions),
                    CreatedAt = agentMsg.Timestamp
                };
                return null;

            case AuthRequiredEvent authReq:
                message = new TaskMessage
                {
                    Id = Guid.NewGuid(),
                    TaskId = run.TaskId,
                    RunId = run.Id,
                    Kind = TaskMessageKind.AuthRequest,
                    Sequence = authReq.Sequence,
                    EventId = authReq.EventId,
                    Content = authReq.AuthUrl,
                    MetadataJson = JsonSerializer.Serialize(new { authReq.RequestId, authReq.Instructions, authReq.ExpiresAt }, MetadataJsonOptions),
                    CreatedAt = authReq.Timestamp
                };
                return null;

            case UserInputRequiredEvent inputReq:
                message = new TaskMessage
                {
                    Id = Guid.NewGuid(),
                    TaskId = run.TaskId,
                    RunId = run.Id,
                    Kind = TaskMessageKind.UserInputRequest,
                    Sequence = inputReq.Sequence,
                    EventId = inputReq.EventId,
                    Content = inputReq.Question,
                    MetadataJson = JsonSerializer.Serialize(new { inputReq.RequestId, inputReq.Options }, MetadataJsonOptions),
                    CreatedAt = inputReq.Timestamp
                };
                return null;

            case RunCompletedEvent completed:
                var targetStatus = completed.Outcome.ToRunStatus();
                if (!IsValidTransition(run.Status, targetStatus))
                {
                    return new EventAck(
                        completed.EventId,
                        completed.Sequence,
                        Accepted: false,
                        Duplicate: false,
                        LastCommittedSequence: run.LastSequence,
                        EventRejectCode.InvalidTransition,
                        $"Invalid terminal transition '{run.Status}' -> '{targetStatus}' (outcome '{completed.Outcome}').");
                }

                run.Status = targetStatus;
                run.Outcome = completed.Outcome;
                run.Summary = completed.Summary;
                run.ErrorCode = completed.ErrorCode;
                run.ErrorMessage = completed.ErrorMessage;
                run.CompletedAt = now;

                if (task is not null)
                {
                    task.Status = completed.Outcome switch
                    {
                        RunOutcome.Completed => AgentTaskStatus.Completed,
                        RunOutcome.Cancelled => AgentTaskStatus.Cancelled,
                        _ => AgentTaskStatus.Failed
                    };
                    task.UpdatedAt = now;
                }

                message = new TaskMessage
                {
                    Id = Guid.NewGuid(),
                    TaskId = run.TaskId,
                    RunId = run.Id,
                    Kind = TaskMessageKind.SystemEvent,
                    Sequence = completed.Sequence,
                    EventId = completed.EventId,
                    Content = completed.Summary ?? completed.ErrorMessage ?? $"Run completed with outcome {completed.Outcome}.",
                    MetadataJson = JsonSerializer.Serialize(new { completed.Outcome, completed.ErrorCode, completed.ErrorMessage }, MetadataJsonOptions),
                    CreatedAt = completed.Timestamp
                };
                return null;

            default:
                return new EventAck(
                    evt.EventId,
                    evt.Sequence,
                    Accepted: false,
                    Duplicate: false,
                    LastCommittedSequence: run.LastSequence,
                    EventRejectCode.None,
                    $"Unsupported event type '{evt.GetType().Name}'.");
        }
    }

    internal static bool IsValidTransition(RunStatus from, RunStatus to) => (from, to) switch
    {
        (RunStatus.Starting, RunStatus.VerifyingProxy or RunStatus.Failed or RunStatus.Cancelled or RunStatus.TimedOut) => true,
        (RunStatus.VerifyingProxy, RunStatus.PreparingWorkspace or RunStatus.Cancelling or RunStatus.Failed or RunStatus.TimedOut) => true,
        (RunStatus.PreparingWorkspace, RunStatus.Running or RunStatus.Cancelling or RunStatus.Failed or RunStatus.TimedOut) => true,
        (RunStatus.Running, RunStatus.WaitingForAuth or RunStatus.WaitingForInput or RunStatus.Cancelling or RunStatus.Completed or RunStatus.Failed or RunStatus.TimedOut) => true,
        (RunStatus.WaitingForAuth, RunStatus.Running or RunStatus.WaitingForAuth or RunStatus.Cancelling or RunStatus.Failed or RunStatus.TimedOut) => true,
        (RunStatus.WaitingForInput, RunStatus.Running or RunStatus.Cancelling or RunStatus.Failed or RunStatus.TimedOut) => true,
        (RunStatus.Cancelling, RunStatus.Cancelled or RunStatus.Failed or RunStatus.TimedOut) => true,
        _ => false
    };

    private static bool IsCompatibleProtocolVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        var expectedMajor = ProtocolConstants.ProtocolVersion.Split('.')[0];
        var actualMajor = version.Trim().Split('.')[0];
        return string.Equals(expectedMajor, actualMajor, StringComparison.Ordinal);
    }

    private static JsonSerializerOptions CreateMetadataJsonOptions()
    {
        var opts = new JsonSerializerOptions();
        ProtocolJson.Configure(opts);
        return opts;
    }

    private static async Task TryRollbackAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx)
    {
        try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
    }
}
