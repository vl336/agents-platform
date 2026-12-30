using ControlPlane.Data.Entities;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.RunnerChannel;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace ControlPlane.Services;

public sealed record SendUserMessageResult(
    Guid MessageId,
    bool DeliveredLive,
    bool RequeuedForNewPod,
    Guid? ActiveRunId);

public interface ITaskMessagingService
{
    /// <summary>
    /// Persists a user message and either delivers it live to the active Pod or re-queues the task
    /// so a new Pod wakes up on the same PVC.
    /// </summary>
    Task<SendUserMessageResult> SendUserMessageAsync(
        Guid taskId,
        string content,
        CancellationToken cancellationToken = default);

    Task<bool> SubmitAuthCodeAsync(
        Guid taskId,
        Guid requestId,
        string code,
        CancellationToken cancellationToken = default);

    Task<bool> SubmitUserInputResponseAsync(
        Guid taskId,
        Guid requestId,
        string answer,
        CancellationToken cancellationToken = default);

    Task<bool> CancelTaskAsync(
        Guid taskId,
        string reason,
        CancellationToken cancellationToken = default);
}

public sealed class TaskMessagingService(
    IUnitOfWorkFactory<IControlPlaneUnitOfWork> unitOfWorkFactory,
    RunnerConnectionRegistry connectionRegistry,
    ILogger<TaskMessagingService> logger,
    TimeProvider? timeProvider = null) : ITaskMessagingService
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<SendUserMessageResult> SendUserMessageAsync(
        Guid taskId,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        var now = _timeProvider.GetUtcNow();
        var messageId = Guid.NewGuid();

        var (activeRunId, requeuedForNewPod) = await unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                // Consistent lock order: AgentTasks FOR UPDATE -> TaskRuns FOR UPDATE.
                var task = await uow.AgentTasks
                    .GetByIdForUpdateAsync(taskId, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new KeyNotFoundException($"Task '{taskId}' not found.");

                var activeRun = await uow.TaskRuns
                    .GetActiveByTaskIdForUpdateAsync(taskId, cancellationToken)
                    .ConfigureAwait(false);

                var canDeliverLive = activeRun is not null && activeRun.Status != RunStatus.Cancelling;

                uow.TaskMessages.Add(new TaskMessage
                {
                    Id = messageId,
                    TaskId = taskId,
                    RunId = canDeliverLive ? activeRun!.Id : null,
                    Kind = TaskMessageKind.UserMessage,
                    Content = content,
                    CreatedAt = now
                });

                if (canDeliverLive)
                {
                    task.UpdatedAt = now;
                    return ((Guid?)activeRun!.Id, false);
                }

                // If the task is already Pending (waiting for first or next Pod), append rather than
                // overwriting the queued prompt so earlier messages are never lost.
                task.Prompt = task.Status == AgentTaskStatus.Pending && !string.IsNullOrWhiteSpace(task.Prompt)
                    ? $"{task.Prompt}\n\n{content}"
                    : content;
                task.Status = AgentTaskStatus.Pending;
                task.UpdatedAt = now;
                return ((Guid?)null, true);
            },
            cancellationToken).ConfigureAwait(false);

        if (activeRunId.HasValue)
        {
            var command = new UserMessageCommand(
                CommandId: Guid.NewGuid(),
                RunId: activeRunId.Value,
                MessageId: messageId,
                Content: content,
                SentAt: now);

            var enqueued = await connectionRegistry.EnqueueAndSendAsync(activeRunId.Value, command, cancellationToken).ConfigureAwait(false);
            if (enqueued)
            {
                logger.LogInformation(
                    "Routed user message {MessageId} live to active run {RunId} (task {TaskId})",
                    messageId,
                    activeRunId.Value,
                    taskId);

                return new SendUserMessageResult(messageId, DeliveredLive: true, RequeuedForNewPod: false, ActiveRunId: activeRunId.Value);
            }

            // Race: the active run closed/completed right between our DB commit and EnqueueAndSendAsync.
            // Re-queue the task unless another active run has already started for this task (bounded retry).
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var newActiveRunId = await RequeueAfterMissedLiveDeliveryAsync(taskId, content, now, cancellationToken).ConfigureAwait(false);
                if (!newActiveRunId.HasValue)
                {
                    requeuedForNewPod = true;
                    break;
                }

                var retryCommand = new UserMessageCommand(
                    CommandId: Guid.NewGuid(),
                    RunId: newActiveRunId.Value,
                    MessageId: messageId,
                    Content: content,
                    SentAt: now);

                if (await connectionRegistry.EnqueueAndSendAsync(newActiveRunId.Value, retryCommand, cancellationToken).ConfigureAwait(false))
                {
                    return new SendUserMessageResult(messageId, DeliveredLive: true, RequeuedForNewPod: false, ActiveRunId: newActiveRunId.Value);
                }
            }
        }

        logger.LogInformation(
            "Saved user message {MessageId} and re-queued task {TaskId} for a new Pod on its existing PVC",
            messageId,
            taskId);

        return new SendUserMessageResult(messageId, DeliveredLive: false, RequeuedForNewPod: requeuedForNewPod, ActiveRunId: null);
    }

    public async Task<bool> SubmitAuthCodeAsync(
        Guid taskId,
        Guid requestId,
        string code,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        var activeRunId = await unitOfWorkFactory.ExecuteReadOnlyAsync(
            uow => uow.TaskRuns.GetIdByTaskIdAndStatusAsync(taskId, RunStatus.WaitingForAuth, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        if (!activeRunId.HasValue)
        {
            return false;
        }

        // ADR-002 §2: never log or persist AuthCodeCommand.Code in plaintext.
        var command = new AuthCodeCommand(
            CommandId: Guid.NewGuid(),
            RunId: activeRunId.Value,
            RequestId: requestId,
            Code: code,
            SubmittedAt: _timeProvider.GetUtcNow());

        var enqueued = await connectionRegistry.EnqueueAndSendAsync(activeRunId.Value, command, cancellationToken).ConfigureAwait(false);
        if (enqueued)
        {
            logger.LogInformation(
                "Dispatched AuthCodeCommand for RequestId={RequestId} to run {RunId} (task {TaskId})",
                requestId,
                activeRunId.Value,
                taskId);
        }

        return enqueued;
    }

    public async Task<bool> SubmitUserInputResponseAsync(
        Guid taskId,
        Guid requestId,
        string answer,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(answer);

        var activeRunId = await unitOfWorkFactory.ExecuteReadOnlyAsync(
            uow => uow.TaskRuns.GetIdByTaskIdAndStatusAsync(taskId, RunStatus.WaitingForInput, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        if (!activeRunId.HasValue)
        {
            return false;
        }

        var command = new UserInputResponseCommand(
            CommandId: Guid.NewGuid(),
            RunId: activeRunId.Value,
            RequestId: requestId,
            Answer: answer,
            RespondedAt: _timeProvider.GetUtcNow());

        return await connectionRegistry.EnqueueAndSendAsync(activeRunId.Value, command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> CancelTaskAsync(
        Guid taskId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Cancelled by user." : reason.Trim();
        var now = _timeProvider.GetUtcNow();

        var (activeRunId, cancelledPending) = await unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                // Consistent lock order: AgentTasks FOR UPDATE -> TaskRuns FOR UPDATE.
                var task = await uow.AgentTasks
                    .GetByIdForUpdateAsync(taskId, cancellationToken)
                    .ConfigureAwait(false);

                if (task is null)
                {
                    return ((Guid?)null, false);
                }

                var activeRun = await uow.TaskRuns
                    .GetActiveByTaskIdForUpdateAsync(taskId, cancellationToken)
                    .ConfigureAwait(false);

                if (activeRun is null)
                {
                    if (task.Status == AgentTaskStatus.Pending)
                    {
                        task.Status = AgentTaskStatus.Cancelled;
                        task.UpdatedAt = now;
                        return ((Guid?)null, true);
                    }

                    return ((Guid?)null, false);
                }

                if (activeRun.Status != RunStatus.Cancelling)
                {
                    activeRun.Status = RunStatus.Cancelling;
                    task.UpdatedAt = now;
                }

                return ((Guid?)activeRun.Id, false);
            },
            cancellationToken).ConfigureAwait(false);

        if (cancelledPending)
        {
            return true;
        }

        if (!activeRunId.HasValue)
        {
            return false;
        }

        connectionRegistry.MarkCancelRequested(activeRunId.Value);
        var command = new CancelTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: activeRunId.Value,
            Reason: effectiveReason,
            RequestedAt: now);

        await connectionRegistry.EnqueueAndSendAsync(activeRunId.Value, command, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Sent CancelTaskCommand to run {RunId} (task {TaskId}): {Reason}", activeRunId.Value, taskId, effectiveReason);
        return true;
    }

    private async Task<Guid?> RequeueAfterMissedLiveDeliveryAsync(
        Guid taskId,
        string content,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return await unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                // Consistent lock order: AgentTasks FOR UPDATE -> TaskRuns FOR UPDATE.
                var task = await uow.AgentTasks
                    .GetByIdForUpdateAsync(taskId, cancellationToken)
                    .ConfigureAwait(false);

                if (task is null)
                {
                    return (Guid?)null;
                }

                // Guard against reverting a newly claimed active run back to Pending.
                var activeRun = await uow.TaskRuns
                    .GetActiveByTaskIdForUpdateAsync(taskId, cancellationToken)
                    .ConfigureAwait(false);

                if (activeRun is not null && activeRun.Status != RunStatus.Cancelling)
                {
                    return (Guid?)activeRun.Id;
                }

                task.Prompt = task.Status == AgentTaskStatus.Pending && !string.IsNullOrWhiteSpace(task.Prompt)
                    ? $"{task.Prompt}\n\n{content}"
                    : content;
                task.Status = AgentTaskStatus.Pending;
                task.UpdatedAt = now;

                return (Guid?)null;
            },
            cancellationToken).ConfigureAwait(false);
    }
}
