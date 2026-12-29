using System.Security.Cryptography;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Integrations;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace ControlPlane.Services;

public sealed class TaskDispatcherOptions
{
    public const string SectionName = "Dispatcher";

    public bool Enabled { get; set; } = true;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
    public string WorkerId { get; set; } = $"cp-{Environment.MachineName}";
}

public sealed record DispatchedSandboxRun(
    Guid TaskId,
    Guid RunId,
    string PvcName,
    string PodName,
    string AuthToken,
    string? GitHubToken = null)
{
    public override string ToString() =>
        $"DispatchedSandboxRun {{ TaskId = {TaskId}, RunId = {RunId}, PvcName = {PvcName}, PodName = {PodName}, AuthToken = [REDACTED], HasGitHubToken = {!string.IsNullOrWhiteSpace(GitHubToken)} }}";
}

/// <summary>
/// Claims Pending tasks from PostgreSQL, issues per-run Runner Tokens, starts sandbox Pods
/// via <see cref="ISandboxOrchestrator"/>, and records assigned Pod/PVC names in PostgreSQL.
/// </summary>
public sealed class TaskDispatcher(
    ITaskQueueService taskQueueService,
    IDbContextFactory<ControlPlaneDbContext> dbContextFactory,
    ISandboxOrchestrator sandboxOrchestrator,
    IRunnerTokenService tokenService,
    RunnerConnectionRegistry connectionRegistry,
    IOptions<TaskDispatcherOptions> optionsAccessor,
    ILogger<TaskDispatcher> logger,
    ISandboxVcsTokenProvider? vcsTokenProvider = null)
{
    private readonly TaskDispatcherOptions _options = optionsAccessor.Value;

    public async Task<DispatchedSandboxRun?> DispatchOnceAsync(CancellationToken cancellationToken = default)
    {
        var claimed = await taskQueueService.TryClaimNextTaskAsync(_options.WorkerId, cancellationToken).ConfigureAwait(false);
        if (claimed is null)
        {
            return null;
        }

        var (task, run) = claimed;
        var expectedPodName = SandboxResourceNames.PodName(run.Id);
        var expectedPvcName = string.IsNullOrWhiteSpace(task.PvcName)
            ? SandboxResourceNames.PvcName(task.Id)
            : task.PvcName.Trim();

        try
        {
            ProxyProfileEntity? proxyProfile;
            await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                proxyProfile = await db.ProxyProfiles
                    .AsNoTracking()
                    .FirstOrDefaultAsync(p => p.Name == run.ProxyProfile, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (proxyProfile is null || !proxyProfile.IsEnabled)
            {
                throw new InvalidOperationException($"Proxy profile '{run.ProxyProfile}' is missing or disabled.");
            }

            // Persist deterministic PodName & PvcName BEFORE creating the Pod so fast-starting Pods
            // never race ahead of DB persistence on PodReadyEvent or RunCompletedEvent cleanup.
            await PersistSandboxNamesAsync(task.Id, run.Id, expectedPvcName, expectedPodName, cancellationToken)
                .ConfigureAwait(false);

            var authToken = tokenService.IssueToken(run.Id, task.Id, expectedPodName);
            var scopedGitHubToken = vcsTokenProvider?.ResolveTokenForRepository(task.RepositoryUrl);

            var started = await sandboxOrchestrator.StartSandboxAsync(
                new StartSandboxRequest(
                    TaskId: task.Id,
                    RunId: run.Id,
                    ExistingPvcName: expectedPvcName,
                    ProxyProfile: run.ProxyProfile,
                    ProxyPort: proxyProfile.ProxyPort,
                    HarnessType: run.HarnessType,
                    AuthToken: authToken,
                    GitHubToken: scopedGitHubToken),
                cancellationToken).ConfigureAwait(false);

            if (!string.Equals(started.PvcName, expectedPvcName, StringComparison.Ordinal) ||
                !string.Equals(started.PodName, expectedPodName, StringComparison.Ordinal))
            {
                await PersistSandboxNamesAsync(task.Id, run.Id, started.PvcName, started.PodName, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            logger.LogInformation(
                "Dispatched task {TaskId} run {RunId} -> Pod '{PodName}' on PVC '{PvcName}' (hasVcsToken={HasVcsToken})",
                task.Id,
                run.Id,
                started.PodName,
                started.PvcName,
                !string.IsNullOrWhiteSpace(scopedGitHubToken));

            return new DispatchedSandboxRun(
                task.Id,
                run.Id,
                started.PvcName,
                started.PodName,
                authToken,
                scopedGitHubToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to start sandbox for task {TaskId} run {RunId}", task.Id, run.Id);
            await MarkStartFailedAsync(task.Id, run.Id, ex.Message).ConfigureAwait(false);

            try
            {
                tokenService.Revoke(run.Id);
                connectionRegistry.CloseRun(run.Id, abortActiveConnection: true);
                await sandboxOrchestrator.CleanupRunAsync(run.Id, expectedPodName, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupEx)
            {
                logger.LogWarning(cleanupEx, "Failed to clean up after sandbox start error for run {RunId}", run.Id);
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            return null;
        }
    }

    private async Task PersistSandboxNamesAsync(
        Guid taskId,
        Guid runId,
        string pvcName,
        string podName,
        CancellationToken cancellationToken)
    {
        await using var probeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                try
                {
                    var now = DateTimeOffset.UtcNow;

                    await db.AgentTasks
                        .Where(t => t.Id == taskId)
                        .ExecuteUpdateAsync(
                            s => s.SetProperty(t => t.PvcName, pvcName)
                                  .SetProperty(t => t.UpdatedAt, now),
                            ct)
                        .ConfigureAwait(false);

                    await db.TaskRuns
                        .Where(r => r.Id == runId)
                        .ExecuteUpdateAsync(
                            s => s.SetProperty(r => r.PodName, podName)
                                  .SetProperty(r => r.PvcName, pvcName),
                            ct)
                        .ConfigureAwait(false);

                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    throw;
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkStartFailedAsync(Guid taskId, Guid runId, string errorMessage)
    {
        try
        {
            await using var probeDb = await dbContextFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            var strategy = probeDb.Database.CreateExecutionStrategy();

            await strategy.ExecuteAsync(
                async ct =>
                {
                    await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                    await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var now = DateTimeOffset.UtcNow;

                        await db.TaskRuns
                            .Where(r => r.Id == runId)
                            .ExecuteUpdateAsync(
                                s => s.SetProperty(r => r.Status, RunStatus.Failed)
                                      .SetProperty(r => r.Outcome, RunOutcome.Failed)
                                      .SetProperty(r => r.ErrorCode, "SANDBOX_START_FAILED")
                                      .SetProperty(r => r.ErrorMessage, errorMessage)
                                      .SetProperty(r => r.Summary, errorMessage)
                                      .SetProperty(r => r.CompletedAt, now),
                                ct)
                            .ConfigureAwait(false);

                        await db.AgentTasks
                            .Where(t => t.Id == taskId && t.Status == AgentTaskStatus.Running)
                            .ExecuteUpdateAsync(
                                s => s.SetProperty(t => t.Status, AgentTaskStatus.Failed)
                                      .SetProperty(t => t.UpdatedAt, now),
                                ct)
                            .ConfigureAwait(false);

                        await tx.CommitAsync(ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                        throw;
                    }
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
