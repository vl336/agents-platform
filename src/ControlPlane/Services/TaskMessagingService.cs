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
    private static readonly RunStatus[] TerminalStatuses =
        [RunStatus.Completed, RunStatus.Failed, RunStatus.Cancelled, RunStatus.TimedOut];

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
                    // Lock the AgentTask row so concurrent message routing and run completion serialize cleanly.
                    var task = await db.AgentTasks
                        .FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE")
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false)
                        ?? throw new KeyNotFoundException($"Task '{taskId}' not found.");

                    var activeRun = await db.TaskRuns
                        .FirstOrDefaultAsync(
                            r => r.TaskId == taskId && !TerminalStatuses.Contains(r.Status),
                            ct)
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
                        // No active pod (or old pod is cancelling): store the new message as the follow-up prompt
                        // and re-queue the task to wake up a new Pod on the existing PVC.
                        task.Prompt = content;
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

            await connectionRegistry.EnqueueAndSendAsync(activeRunId.Value, command, cancellationToken).ConfigureAwait(false);
            logger.LogInformation(
                "Routed user message {MessageId} live to active run {RunId} (task {TaskId})",
                messageId,
                activeRunId.Value,
                taskId);

            return new SendUserMessageResult(messageId, DeliveredLive: true, RequeuedForNewPod: false, ActiveRunId: activeRunId.Value);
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

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var activeRun = await db.TaskRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.TaskId == taskId && !TerminalStatuses.Contains(r.Status),
                cancellationToken)
            .ConfigureAwait(false);

        if (activeRun is null)
        {
            return false;
        }

        // ADR-002 §2: never log or persist AuthCodeCommand.Code in plaintext.
        var command = new AuthCodeCommand(
            CommandId: Guid.NewGuid(),
            RunId: activeRun.Id,
            RequestId: requestId,
            Code: code,
            SubmittedAt: _timeProvider.GetUtcNow());

        await connectionRegistry.EnqueueAndSendAsync(activeRun.Id, command, cancellationToken).ConfigureAwait(false);
        logger.LogInformation(
            "Dispatched AuthCodeCommand for RequestId={RequestId} to run {RunId} (task {TaskId})",
            requestId,
            activeRun.Id,
            taskId);

        return true;
    }

    public async Task<bool> SubmitUserInputResponseAsync(
        Guid taskId,
        Guid requestId,
        string answer,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(answer);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var activeRun = await db.TaskRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.TaskId == taskId && !TerminalStatuses.Contains(r.Status),
                cancellationToken)
            .ConfigureAwait(false);

        if (activeRun is null)
        {
            return false;
        }

        var command = new UserInputResponseCommand(
            CommandId: Guid.NewGuid(),
            RunId: activeRun.Id,
            RequestId: requestId,
            Answer: answer,
            RespondedAt: _timeProvider.GetUtcNow());

        await connectionRegistry.EnqueueAndSendAsync(activeRun.Id, command, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> CancelTaskAsync(
        Guid taskId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Cancelled by user." : reason.Trim();
        var now = _timeProvider.GetUtcNow();

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var task = await db.AgentTasks.FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            return false;
        }

        var activeRun = await db.TaskRuns
            .FirstOrDefaultAsync(
                r => r.TaskId == taskId && !TerminalStatuses.Contains(r.Status),
                cancellationToken)
            .ConfigureAwait(false);

        if (activeRun is null)
        {
            if (task.Status == AgentTaskStatus.Pending)
            {
                task.Status = AgentTaskStatus.Cancelled;
                task.UpdatedAt = now;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }

            return false;
        }

        connectionRegistry.MarkCancelRequested(activeRun.Id);
        var command = new CancelTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: activeRun.Id,
            Reason: effectiveReason,
            RequestedAt: now);

        await connectionRegistry.EnqueueAndSendAsync(activeRun.Id, command, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Sent CancelTaskCommand to run {RunId} (task {TaskId}): {Reason}", activeRun.Id, taskId, effectiveReason);
        return true;
    }
}
