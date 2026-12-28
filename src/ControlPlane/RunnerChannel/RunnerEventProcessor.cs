using System.Text;
using System.Text.Json;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Integrations;
using ControlPlane.Orchestration;
using ControlPlane.Services;
using Microsoft.AspNetCore.SignalR;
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
    ISessionStateProtector sessionStateProtector,
    ILogger<RunnerEventProcessor> logger,
    TimeProvider? timeProvider = null,
    IIssueTrackerPublisher? issueTrackerPublisher = null)
{
    private static readonly JsonSerializerOptions MetadataJsonOptions = CreateMetadataJsonOptions();
    private static readonly TimeSpan DefaultQuotaCooldown = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinQuotaCooldown = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxQuotaCooldown = TimeSpan.FromHours(24);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<EventAck> ProcessEventAsync(
        RunnerTokenClaims claims,
        IRunnerEvent evt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(evt);

        // Enforce active session revocation/expiry even on already-open SignalR connections.
        if (!tokenService.IsSessionAllowed(claims))
        {
            return new EventAck(evt.EventId, evt.Sequence, Accepted: false, Duplicate: false, LastCommittedSequence: 0, EventRejectCode.Unauthorized, "Runner token is expired or revoked.");
        }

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

        if (evt is RunLogEvent logSizeEvt &&
            Encoding.UTF8.GetByteCount(logSizeEvt.Text) > ProtocolConstants.MaxLogChunkBytes)
        {
            return new EventAck(
                evt.EventId,
                evt.Sequence,
                Accepted: false,
                Duplicate: false,
                LastCommittedSequence: 0,
                EventRejectCode.PayloadTooLarge,
                $"RunLogEvent.Text exceeds MaxLogChunkBytes ({ProtocolConstants.MaxLogChunkBytes} bytes).");
        }

        if (evt is SessionStateUpdatedEvent sessionSizeEvt)
        {
            if (string.IsNullOrWhiteSpace(sessionSizeEvt.SessionBundleBase64))
            {
                return new EventAck(
                    evt.EventId,
                    evt.Sequence,
                    Accepted: false,
                    Duplicate: false,
                    LastCommittedSequence: 0,
                    EventRejectCode.None,
                    "SessionStateUpdatedEvent.SessionBundleBase64 must not be empty.");
            }

            if (Encoding.UTF8.GetByteCount(sessionSizeEvt.SessionBundleBase64) > ProtocolConstants.MaxSessionBundleBytes)
            {
                return new EventAck(
                    evt.EventId,
                    evt.Sequence,
                    Accepted: false,
                    Duplicate: false,
                    LastCommittedSequence: 0,
                    EventRejectCode.PayloadTooLarge,
                    $"SessionStateUpdatedEvent.SessionBundleBase64 exceeds MaxSessionBundleBytes ({ProtocolConstants.MaxSessionBundleBytes} bytes).");
            }
        }

        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        StartTaskCommand? startTaskToSend = null;
        string? podNameToCleanup = null;
        var markTerminal = false;
        AgentTask? taskSnapshotForPublish = null;
        TaskRun? runSnapshotForPublish = null;
        string? lastAgentMessageForPublish = null;
        AuthRequiredEvent? authRequiredForPublish = null;

        var ack = await strategy.ExecuteAsync(
            async ct =>
            {
                startTaskToSend = null;
                podNameToCleanup = null;
                markTerminal = false;
                taskSnapshotForPublish = null;
                runSnapshotForPublish = null;
                lastAgentMessageForPublish = null;
                authRequiredForPublish = null;

                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                try
                {
                    // Consistent lock order across the entire codebase: AgentTasks FOR UPDATE -> TaskRuns FOR UPDATE.
                    var task = await db.AgentTasks
                        .FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {claims.TaskId} FOR UPDATE")
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    var run = await db.TaskRuns
                        .FromSqlInterpolated($"SELECT * FROM \"TaskRuns\" WHERE \"Id\" = {claims.RunId} FOR UPDATE")
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (run is null || run.TaskId != claims.TaskId)
                    {
                        await TryRollbackAsync(tx).ConfigureAwait(false);
                        return new EventAck(evt.EventId, evt.Sequence, Accepted: false, Duplicate: false, LastCommittedSequence: 0, EventRejectCode.Unauthorized, "Run not found or token tid mismatch.");
                    }

                    var now = _timeProvider.GetUtcNow();

                    // 1. Idempotency check by (RunId, EventId) — valid even in terminal grace period.
                    var isDuplicate = await db.TaskMessages
                        .AnyAsync(m => m.RunId == claims.RunId && m.EventId == evt.EventId, ct)
                        .ConfigureAwait(false);
                    if (isDuplicate)
                    {
                        // If a duplicate PodReadyEvent arrives while still in Starting and StartTaskCommand
                        // was not issued (e.g. lost before send or after ControlPlane restart), re-issue it.
                        if (evt is PodReadyEvent &&
                            run.Status == RunStatus.Starting &&
                            task is not null &&
                            !connectionRegistry.HasSentStartTask(run.Id))
                        {
                            startTaskToSend = await BuildStartTaskCommandAsync(db, run, task, now, ct).ConfigureAwait(false);
                        }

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

                    var reject = ApplyEventToEntities(run, task, evt, now, out var message);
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
                        startTaskToSend = await BuildStartTaskCommandAsync(db, run, task, now, ct).ConfigureAwait(false);
                    }

                    if (evt is SessionStateUpdatedEvent sessionEvt && run.HarnessProfileId.HasValue)
                    {
                        var profile = await db.HarnessAccountProfiles
                            .FromSqlInterpolated($"SELECT * FROM \"HarnessAccountProfiles\" WHERE \"Id\" = {run.HarnessProfileId.Value} FOR UPDATE")
                            .FirstOrDefaultAsync(ct)
                            .ConfigureAwait(false);

                        if (profile is not null)
                        {
                            profile.SessionStateEncrypted = sessionStateProtector.Encrypt(sessionEvt.SessionBundleBase64);
                            if (profile.Status != HarnessAccountStatus.Disabled)
                            {
                                profile.Status = HarnessAccountStatus.Active;
                                profile.StatusReason = null;
                                profile.CooldownUntil = null;
                            }

                            profile.UpdatedAt = now;
                        }
                    }

                    if (evt is AuthRequiredEvent authReqEvt &&
                        task is not null &&
                        !string.IsNullOrWhiteSpace(task.ExternalProvider))
                    {
                        taskSnapshotForPublish = task;
                        authRequiredForPublish = authReqEvt;
                    }

                    if (evt is RunCompletedEvent completedEvt)
                    {
                        markTerminal = true;
                        podNameToCleanup = run.PodName;

                        if (task is not null && !string.IsNullOrWhiteSpace(task.ExternalProvider))
                        {
                            taskSnapshotForPublish = task;
                            runSnapshotForPublish = run;
                            lastAgentMessageForPublish = await db.TaskMessages
                                .AsNoTracking()
                                .Where(m => m.RunId == run.Id && m.Kind == TaskMessageKind.AgentMessage)
                                .OrderByDescending(m => m.Sequence)
                                .ThenByDescending(m => m.CreatedAt)
                                .Select(m => m.Content)
                                .FirstOrDefaultAsync(ct)
                                .ConfigureAwait(false);
                        }

                        if (run.HarnessProfileId.HasValue)
                        {
                            var isNeedsReauth = string.Equals(
                                completedEvt.ErrorCode,
                                ProtocolErrorCodes.NeedsReauth,
                                StringComparison.OrdinalIgnoreCase);
                            var isQuotaExceeded = string.Equals(
                                completedEvt.ErrorCode,
                                ProtocolErrorCodes.QuotaExceeded,
                                StringComparison.OrdinalIgnoreCase);
                            var isCompletedOk = completedEvt.Outcome == RunOutcome.Completed;

                            if (isNeedsReauth || isQuotaExceeded || isCompletedOk)
                            {
                                var profile = await db.HarnessAccountProfiles
                                    .FromSqlInterpolated($"SELECT * FROM \"HarnessAccountProfiles\" WHERE \"Id\" = {run.HarnessProfileId.Value} FOR UPDATE")
                                    .FirstOrDefaultAsync(ct)
                                    .ConfigureAwait(false);

                                if (profile is not null && profile.Status != HarnessAccountStatus.Disabled)
                                {
                                    if (isNeedsReauth)
                                    {
                                        var rawReason = string.IsNullOrWhiteSpace(completedEvt.ErrorMessage)
                                            ? "Authorization required."
                                            : completedEvt.ErrorMessage;
                                        profile.Status = HarnessAccountStatus.NeedsReauth;
                                        profile.CooldownUntil = null;
                                        profile.StatusReason = rawReason.Length <= 500 ? rawReason : rawReason[..500];
                                        profile.UpdatedAt = now;
                                    }
                                    else if (isQuotaExceeded && profile.Status != HarnessAccountStatus.NeedsReauth)
                                    {
                                        var rawReason = string.IsNullOrWhiteSpace(completedEvt.ErrorMessage)
                                            ? "Harness quota exceeded (429)."
                                            : completedEvt.ErrorMessage;
                                        var cooldownUntil = ResolveCooldownUntil(completedEvt.RetryAfter, now);
                                        if (profile.Status == HarnessAccountStatus.Cooldown &&
                                            profile.CooldownUntil is not null &&
                                            profile.CooldownUntil.Value > cooldownUntil)
                                        {
                                            cooldownUntil = profile.CooldownUntil.Value;
                                        }

                                        profile.Status = HarnessAccountStatus.Cooldown;
                                        profile.CooldownUntil = cooldownUntil;
                                        profile.StatusReason = rawReason.Length <= 500 ? rawReason : rawReason[..500];
                                        profile.UpdatedAt = now;
                                    }
                                    else if (isCompletedOk &&
                                             profile.Status == HarnessAccountStatus.Cooldown &&
                                             (profile.CooldownUntil is null || profile.CooldownUntil <= now))
                                    {
                                        profile.Status = HarnessAccountStatus.Active;
                                        profile.CooldownUntil = null;
                                        profile.StatusReason = null;
                                        profile.UpdatedAt = now;
                                    }
                                }
                            }
                        }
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
                await connectionRegistry.EnqueueAndSendAsync(claims.RunId, startTaskToSend, cancellationToken).ConfigureAwait(false);
            }

            if (issueTrackerPublisher is not null &&
                taskSnapshotForPublish is not null &&
                authRequiredForPublish is not null)
            {
                await issueTrackerPublisher.PublishAuthRequiredAsync(
                    taskSnapshotForPublish,
                    authRequiredForPublish,
                    CancellationToken.None).ConfigureAwait(false);
            }

            if (markTerminal)
            {
                tokenService.MarkTerminal(claims.RunId);
                connectionRegistry.CloseRun(claims.RunId, abortActiveConnection: false);

                if (issueTrackerPublisher is not null &&
                    taskSnapshotForPublish is not null &&
                    runSnapshotForPublish is not null)
                {
                    await issueTrackerPublisher.PublishRunCompletedAsync(
                        taskSnapshotForPublish,
                        runSnapshotForPublish,
                        lastAgentMessageForPublish,
                        CancellationToken.None).ConfigureAwait(false);
                }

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
        else if (ack.Accepted && ack.Duplicate && startTaskToSend is not null)
        {
            await connectionRegistry.EnqueueAndSendAsync(claims.RunId, startTaskToSend, cancellationToken).ConfigureAwait(false);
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

        if (!tokenService.IsSessionAllowed(claims))
        {
            throw new HubException("Runner token is expired or revoked.");
        }

        if (message.RunId != claims.RunId)
        {
            logger.LogWarning(
                "SECURITY: Runner token sub={TokenRunId} sent Heartbeat for RunId={PayloadRunId}",
                claims.RunId,
                message.RunId);
            throw new HubException("Token sub does not match HeartbeatMessage.RunId.");
        }

        var now = _timeProvider.GetUtcNow();
        long lastCommittedSequence = 0;
        var isRunActive = false;
        var isCancellingInDb = false;

        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(
            async ct =>
            {
                isRunActive = false;
                isCancellingInDb = false;

                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                var run = await db.TaskRuns.FirstOrDefaultAsync(r => r.Id == claims.RunId, ct).ConfigureAwait(false);
                if (run is not null)
                {
                    lastCommittedSequence = run.LastSequence;
                    isCancellingInDb = run.Status == RunStatus.Cancelling;
                    if (!run.Status.IsTerminal())
                    {
                        isRunActive = true;
                        run.LastHeartbeatAt = now;
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);

        var cancelRequested = connectionRegistry.IsCancelRequested(claims.RunId) || isCancellingInDb;
        var refreshedToken = isRunActive ? tokenService.TryRotateIfNeeded(claims) : null;

        return new HeartbeatAck(
            ServerTime: now,
            CancelRequested: cancelRequested,
            LastCommittedSequence: lastCommittedSequence,
            RefreshedToken: refreshedToken);
    }

    private static async Task<StartTaskCommand> BuildStartTaskCommandAsync(
        ControlPlaneDbContext db,
        TaskRun run,
        AgentTask task,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var proxyProfile = await db.ProxyProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Name == run.ProxyProfile, ct)
            .ConfigureAwait(false);

        IReadOnlyDictionary<string, string>? options = null;
        if (!string.IsNullOrWhiteSpace(task.OptionsJson))
        {
            try
            {
                options = JsonSerializer.Deserialize<Dictionary<string, string>>(task.OptionsJson, MetadataJsonOptions);
            }
            catch (JsonException)
            {
                options = null;
            }
        }

        // Deterministic CommandId = run.Id so any re-issued StartTaskCommand is safely deduplicated by PodRunner.
        return new StartTaskCommand(
            CommandId: run.Id,
            RunId: run.Id,
            TaskId: task.Id,
            RepositoryUrl: task.RepositoryUrl,
            BranchName: task.BranchName,
            Prompt: task.Prompt,
            HarnessType: run.HarnessType,
            ProxyProfile: run.ProxyProfile,
            IssuedAt: now,
            ExpectedExitIp: proxyProfile?.ExpectedExitIp,
            ExpectedExitCidr: proxyProfile?.ExpectedExitCidr,
            Options: options);
    }

    private static EventAck? ApplyEventToEntities(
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
                if (task is not null && task.Status != AgentTaskStatus.Pending)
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

            case SessionStateUpdatedEvent sessionEvt:
                // Never persist plaintext session bundle in TaskMessages.
                message = new TaskMessage
                {
                    Id = Guid.NewGuid(),
                    TaskId = run.TaskId,
                    RunId = run.Id,
                    Kind = TaskMessageKind.SystemEvent,
                    Sequence = sessionEvt.Sequence,
                    EventId = sessionEvt.EventId,
                    Content = "Harness session state updated.",
                    MetadataJson = JsonSerializer.Serialize(new { run.HarnessProfileId }, MetadataJsonOptions),
                    CreatedAt = sessionEvt.Timestamp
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

                // Preserve AgentTaskStatus.Pending if a follow-up user message already re-queued the task
                // while this run was cancelling/finishing.
                if (task is not null && task.Status != AgentTaskStatus.Pending)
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

    private static DateTimeOffset ResolveCooldownUntil(DateTimeOffset? requestedRetryAfter, DateTimeOffset now)
    {
        if (requestedRetryAfter is null)
        {
            return now + DefaultQuotaCooldown;
        }

        var minUntil = now + MinQuotaCooldown;
        var maxUntil = now + MaxQuotaCooldown;

        if (requestedRetryAfter.Value < minUntil)
        {
            return minUntil;
        }

        return requestedRetryAfter.Value > maxUntil ? maxUntil : requestedRetryAfter.Value;
    }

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
