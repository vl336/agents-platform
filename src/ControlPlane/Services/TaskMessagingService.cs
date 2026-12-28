using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.RunnerChannel;
using Microsoft.EntityFrameworkCore;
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
    IDbContextFactory<ControlPlaneDbContext> dbContextFactory,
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
        Guid? activeRunId = null;
        var requeuedForNewPod = false;

        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(
            async ct =>
            {
                activeRunId = null;
                requeuedForNewPod = false;

                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                try
                {
                    // Consistent lock order: AgentTasks FOR UPDATE -> TaskRuns FOR UPDATE.
                    var task = await db.AgentTasks
                        .FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE")
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false)
                        ?? throw new KeyNotFoundException($"Task '{taskId}' not found.");

                    var activeRun = await db.TaskRuns
                        .FromSqlInterpolated($"""
                            SELECT * FROM "TaskRuns"
                            WHERE "TaskId" = {taskId}
                              AND "Status" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')
                            FOR UPDATE
                            """)
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    var canDeliverLive = activeRun is not null && activeRun.Status != RunStatus.Cancelling;

                    db.TaskMessages.Add(new TaskMessage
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
                        activeRunId = activeRun!.Id;
                        task.UpdatedAt = now;
                    }
                    else
                    {
                        // If the task is already Pending (waiting for first or next Pod), append rather than
                        // overwriting the queued prompt so earlier messages are never lost.
                        task.Prompt = task.Status == AgentTaskStatus.Pending && !string.IsNullOrWhiteSpace(task.Prompt)
                            ? $"{task.Prompt}\n\n{content}"
                            : content;
                        task.Status = AgentTaskStatus.Pending;
                        task.UpdatedAt = now;
                        requeuedForNewPod = true;
                    }

                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    throw;
                }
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
            // Re-queue the task unless another active run has already started for this task.
            var newActiveRunId = await RequeueAfterMissedLiveDeliveryAsync(taskId, content, now, cancellationToken).ConfigureAwait(false);
            if (newActiveRunId.HasValue)
            {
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

                // If the replacement run also closed before enqueue, fall through without overwriting an active run.
                return new SendUserMessageResult(messageId, DeliveredLive: false, RequeuedForNewPod: false, ActiveRunId: null);
            }

            requeuedForNewPod = true;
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

        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        var activeRunId = await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                var activeRun = await db.TaskRuns
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        r => r.TaskId == taskId && r.Status == RunStatus.WaitingForAuth,
                        ct)
                    .ConfigureAwait(false);
                return activeRun?.Id;
            },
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

        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        var activeRunId = await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                var activeRun = await db.TaskRuns
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        r => r.TaskId == taskId && r.Status == RunStatus.WaitingForInput,
                        ct)
                    .ConfigureAwait(false);
                return activeRun?.Id;
            },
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

        Guid? activeRunId = null;
        var cancelledPending = false;

        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(
            async ct =>
            {
                activeRunId = null;
                cancelledPending = false;

                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                try
                {
                    var task = await db.AgentTasks
                        .FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE")
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (task is null)
                    {
                        await tx.RollbackAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    var activeRun = await db.TaskRuns
                        .FromSqlInterpolated($"""
                            SELECT * FROM "TaskRuns"
                            WHERE "TaskId" = {taskId}
                              AND "Status" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')
                            FOR UPDATE
                            """)
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (activeRun is null)
                    {
                        if (task.Status == AgentTaskStatus.Pending)
                        {
                            task.Status = AgentTaskStatus.Cancelled;
                            task.UpdatedAt = now;
                            await db.SaveChangesAsync(ct).ConfigureAwait(false);
                            await tx.CommitAsync(ct).ConfigureAwait(false);
                            cancelledPending = true;
                            return;
                        }

                        await tx.RollbackAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    if (activeRun.Status != RunStatus.Cancelling)
                    {
                        activeRun.Status = RunStatus.Cancelling;
                        task.UpdatedAt = now;
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    }

                    activeRunId = activeRun.Id;
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    throw;
                }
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
        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                try
                {
                    var task = await db.AgentTasks
                        .FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE")
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (task is null)
                    {
                        await tx.CommitAsync(ct).ConfigureAwait(false);
                        return (Guid?)null;
                    }

                    // Guard against reverting a newly claimed active run back to Pending.
                    var activeRun = await db.TaskRuns
                        .FromSqlInterpolated($"""
                            SELECT * FROM "TaskRuns"
                            WHERE "TaskId" = {taskId}
                              AND "Status" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')
                            FOR UPDATE
                            """)
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (activeRun is not null && activeRun.Status != RunStatus.Cancelling)
                    {
                        await tx.CommitAsync(ct).ConfigureAwait(false);
                        return (Guid?)activeRun.Id;
                    }

                    task.Prompt = task.Status == AgentTaskStatus.Pending && !string.IsNullOrWhiteSpace(task.Prompt)
                        ? $"{task.Prompt}\n\n{content}"
                        : content;
                    task.Status = AgentTaskStatus.Pending;
                    task.UpdatedAt = now;
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);

                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return (Guid?)null;
                }
                catch
                {
                    try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    throw;
                }
            },
            cancellationToken).ConfigureAwait(false);
    }
}
