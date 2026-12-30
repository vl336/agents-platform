using System.Text;
using System.Text.Json;
using ControlPlane.Data.Entities;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.Orchestration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

/// <summary>
/// Processes incoming <see cref="IRunnerEvent"/> messages from <see cref="RunnerHub"/>,
/// enforcing ADR-002 invariants (EventId idempotency, strict Sequence ordering, RunStatus
/// state machine, PostgreSQL persistence, StartTaskCommand dispatch, and post-completion cleanup).
/// </summary>
public sealed class RunnerEventProcessor(
    IUnitOfWorkFactory<IControlPlaneUnitOfWork> unitOfWorkFactory,
    RunnerConnectionRegistry connectionRegistry,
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

        StartTaskCommand? startTaskToSend = null;
        string? podNameToCleanup = null;
        var markTerminal = false;

        var ack = await unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                startTaskToSend = null;
                podNameToCleanup = null;
                markTerminal = false;

                // Consistent lock order across the entire codebase: AgentTasks FOR UPDATE -> TaskRuns FOR UPDATE.
                var task = await uow.AgentTasks
                    .GetByIdForUpdateAsync(claims.TaskId, cancellationToken)
                    .ConfigureAwait(false);

                var run = await uow.TaskRuns
                    .GetByIdForUpdateAsync(claims.RunId, cancellationToken)
                    .ConfigureAwait(false);

                if (run is null || run.TaskId != claims.TaskId)
                {
                    return new EventAck(evt.EventId, evt.Sequence, Accepted: false, Duplicate: false, LastCommittedSequence: 0, EventRejectCode.Unauthorized, "Run not found or token tid mismatch.");
                }

                var now = _timeProvider.GetUtcNow();

                // 1. Idempotency check by (RunId, EventId) — valid even after run reaches a terminal status.
                var isDuplicate = await uow.TaskMessages
                    .ExistsByRunAndEventIdAsync(claims.RunId, evt.EventId, cancellationToken)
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
                        startTaskToSend = await BuildStartTaskCommandAsync(uow, run, task, now, cancellationToken).ConfigureAwait(false);
                    }

                    return new EventAck(evt.EventId, evt.Sequence, Accepted: true, Duplicate: true, LastCommittedSequence: run.LastSequence);
                }

                // 2. Reject new events on terminal runs.
                if (run.Status.IsTerminal())
                {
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
                    return reject;
                }

                run.LastSequence = evt.Sequence;
                run.LastHeartbeatAt = now;
                if (message is not null)
                {
                    uow.TaskMessages.Add(message);
                }

                if (evt is PodReadyEvent && task is not null && !connectionRegistry.HasSentStartTask(run.Id))
                {
                    startTaskToSend = await BuildStartTaskCommandAsync(uow, run, task, now, cancellationToken).ConfigureAwait(false);
                }

                if (evt is RunCompletedEvent)
                {
                    markTerminal = true;
                    podNameToCleanup = run.PodName;
                }

                return new EventAck(evt.EventId, evt.Sequence, Accepted: true, Duplicate: false, LastCommittedSequence: run.LastSequence);
            },
            cancellationToken).ConfigureAwait(false);

        if (ack.Accepted && !ack.Duplicate)
        {
            if (startTaskToSend is not null)
            {
                await connectionRegistry.EnqueueAndSendAsync(claims.RunId, startTaskToSend, cancellationToken).ConfigureAwait(false);
            }

            if (markTerminal)
            {
                connectionRegistry.CloseRun(claims.RunId, abortActiveConnection: false);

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

        if (message.RunId != claims.RunId)
        {
            logger.LogWarning(
                "SECURITY: Runner token sub={TokenRunId} sent Heartbeat for RunId={PayloadRunId}",
                claims.RunId,
                message.RunId);
            throw new HubException("Token sub does not match HeartbeatMessage.RunId.");
        }

        var now = _timeProvider.GetUtcNow();

        var (lastCommittedSequence, isCancellingInDb) = await unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                var run = await uow.TaskRuns.GetByIdAsync(claims.RunId, cancellationToken).ConfigureAwait(false);
                if (run is null)
                {
                    return (0L, false);
                }

                var cancelling = run.Status == RunStatus.Cancelling;
                if (!run.Status.IsTerminal())
                {
                    run.LastHeartbeatAt = now;
                }

                return (run.LastSequence, cancelling);
            },
            cancellationToken).ConfigureAwait(false);

        var cancelRequested = connectionRegistry.IsCancelRequested(claims.RunId) || isCancellingInDb;

        return new HeartbeatAck(
            ServerTime: now,
            CancelRequested: cancelRequested,
            LastCommittedSequence: lastCommittedSequence);
    }

    private static async Task<StartTaskCommand> BuildStartTaskCommandAsync(
        IControlPlaneUnitOfWork uow,
        TaskRun run,
        AgentTask task,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var proxyProfile = await uow.ProxyProfiles
            .GetByNameReadOnlyAsync(run.ProxyProfile, ct)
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
                run.ErrorCode = completed.ErrorCode is { Length: > 100 }
                    ? completed.ErrorCode[..100]
                    : completed.ErrorCode;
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
        (RunStatus.Cancelling, RunStatus.Cancelling or RunStatus.Completed or RunStatus.Cancelled or RunStatus.Failed or RunStatus.TimedOut) => true,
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
}
