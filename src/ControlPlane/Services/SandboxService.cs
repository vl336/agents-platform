using ControlPlane.Data.Entities;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Services;

public sealed record SandboxSession(
    Guid TaskId,
    Guid RunId,
    string SandboxId,
    string AuthToken,
    bool HasGitHubToken = false)
{
    public override string ToString() =>
        $"SandboxSession {{ TaskId = {TaskId}, RunId = {RunId}, SandboxId = {SandboxId}, AuthToken = [REDACTED], HasGitHubToken = {HasGitHubToken} }}";
}

public interface ISandboxService
{
    /// <summary>
    /// Starts (or wakes up) the task's sandbox for the given run, persisting sandbox binding
    /// before launch, issuing credentials, and starting the underlying sandbox runtime.
    /// </summary>
    Task<SandboxSession> StartAsync(
        AgentTask task,
        TaskRun run,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the active sandbox instance for the given run, closing any active runner channel
    /// and cleaning up ephemeral runtime resources while preserving the task's persistent state.
    /// </summary>
    Task StopAsync(
        Guid runId,
        CancellationToken cancellationToken = default);
}

internal sealed class SandboxService(
    IUnitOfWorkFactory<IControlPlaneUnitOfWork> unitOfWorkFactory,
    ISandboxOrchestrator sandboxOrchestrator,
    IRunnerTokenService tokenService,
    RunnerConnectionRegistry connectionRegistry,
    IOptions<ProxyOptions> proxyOptionsAccessor,
    GitHubSandboxTokenProvider gitHubTokenProvider,
    ILogger<SandboxService> logger) : ISandboxService
{
    private readonly ProxyOptions _proxyOptions = proxyOptionsAccessor.Value;

    public async Task<SandboxSession> StartAsync(
        AgentTask task,
        TaskRun run,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(run);

        if (run.TaskId != task.Id)
        {
            throw new ArgumentException(
                $"TaskRun '{run.Id}' belongs to task '{run.TaskId}', expected '{task.Id}'.",
                nameof(run));
        }

        var expectedPodName = SandboxResourceNames.PodName(run.Id);
        var expectedPvcName = string.IsNullOrWhiteSpace(task.PvcName)
            ? SandboxResourceNames.PvcName(task.Id)
            : task.PvcName.Trim();

        // Persist deterministic PodName & PvcName BEFORE creating the Pod so fast-starting Pods
        // never race ahead of DB persistence on PodReadyEvent or RunCompletedEvent cleanup.
        await PersistSandboxNamesAsync(task.Id, run.Id, expectedPvcName, expectedPodName, cancellationToken)
            .ConfigureAwait(false);

        var authToken = tokenService.IssueToken(run.Id, task.Id, expectedPodName);
        var scopedGitHubToken = gitHubTokenProvider.ResolveTokenForRepository(task.RepositoryUrl);

        var started = await sandboxOrchestrator.StartSandboxAsync(
            new StartSandboxRequest(
                TaskId: task.Id,
                RunId: run.Id,
                ExistingPvcName: expectedPvcName,
                ProxyHost: _proxyOptions.Host,
                ProxyPort: _proxyOptions.Port,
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

        var hasGitHubToken = !string.IsNullOrWhiteSpace(scopedGitHubToken);

        logger.LogDebug(
            "Started sandbox for task {TaskId} run {RunId} -> Pod '{PodName}' on PVC '{PvcName}' (hasGhToken={HasGhToken})",
            task.Id,
            run.Id,
            started.PodName,
            started.PvcName,
            hasGitHubToken);

        return new SandboxSession(
            task.Id,
            run.Id,
            started.PodName,
            authToken,
            hasGitHubToken);
    }

    public async Task StopAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        connectionRegistry.CloseRun(runId, abortActiveConnection: true);
        await sandboxOrchestrator
            .CleanupRunAsync(runId, SandboxResourceNames.PodName(runId), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task PersistSandboxNamesAsync(
        Guid taskId,
        Guid runId,
        string pvcName,
        string podName,
        CancellationToken cancellationToken)
    {
        await unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                var now = DateTimeOffset.UtcNow;

                await uow.AgentTasks
                    .UpdatePvcNameAsync(taskId, pvcName, now, cancellationToken)
                    .ConfigureAwait(false);

                await uow.TaskRuns
                    .UpdateSandboxNamesAsync(runId, podName, pvcName, cancellationToken)
                    .ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }
}
