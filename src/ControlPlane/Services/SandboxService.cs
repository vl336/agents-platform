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
    string VolumeId,
    string AuthToken,
    bool HasGitHubToken = false)
{
    public override string ToString() =>
        $"SandboxSession {{ TaskId = {TaskId}, RunId = {RunId}, SandboxId = {SandboxId}, VolumeId = {VolumeId}, AuthToken = [REDACTED], HasGitHubToken = {HasGitHubToken} }}";
}

public interface ISandboxService
{
    /// <summary>
    /// Starts a sandbox attached to the task's persistent volume for the given run,
    /// persisting sandbox/volume binding before launch, issuing credentials, and starting
    /// the underlying sandbox runtime.
    /// </summary>
    Task<SandboxSession> StartAsync(
        AgentTask task,
        TaskRun run,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the active sandbox instance for the given run, closing any active runner channel
    /// and cleaning up ephemeral runtime resources while preserving the task's persistent volume.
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

        var expectedSandboxId = SandboxResourceNames.PodName(run.Id);
        var expectedVolumeId = string.IsNullOrWhiteSpace(task.PvcName)
            ? SandboxResourceNames.PvcName(task.Id)
            : task.PvcName.Trim();

        // Persist deterministic SandboxId & VolumeId BEFORE starting the sandbox so fast-starting
        // instances never race ahead of DB persistence on PodReadyEvent or RunCompletedEvent cleanup.
        await PersistSandboxBindingAsync(task.Id, run.Id, expectedVolumeId, expectedSandboxId, cancellationToken)
            .ConfigureAwait(false);

        var authToken = tokenService.IssueToken(run.Id, task.Id, expectedSandboxId);
        var scopedGitHubToken = gitHubTokenProvider.ResolveTokenForRepository(task.RepositoryUrl);

        var started = await sandboxOrchestrator.StartSandboxAsync(
            new StartSandboxRequest(
                TaskId: task.Id,
                RunId: run.Id,
                ExistingVolumeId: expectedVolumeId,
                ProxyHost: _proxyOptions.Host,
                ProxyPort: _proxyOptions.Port,
                HarnessType: run.HarnessType,
                AuthToken: authToken,
                GitHubToken: scopedGitHubToken),
            cancellationToken).ConfigureAwait(false);

        if (!string.Equals(started.VolumeId, expectedVolumeId, StringComparison.Ordinal) ||
            !string.Equals(started.SandboxId, expectedSandboxId, StringComparison.Ordinal))
        {
            await PersistSandboxBindingAsync(task.Id, run.Id, started.VolumeId, started.SandboxId, CancellationToken.None)
                .ConfigureAwait(false);
        }

        var hasGitHubToken = !string.IsNullOrWhiteSpace(scopedGitHubToken);

        logger.LogDebug(
            "Started sandbox '{SandboxId}' on volume '{VolumeId}' for task {TaskId} run {RunId} (hasGhToken={HasGhToken})",
            started.SandboxId,
            started.VolumeId,
            task.Id,
            run.Id,
            hasGitHubToken);

        return new SandboxSession(
            task.Id,
            run.Id,
            started.SandboxId,
            started.VolumeId,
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

    private async Task PersistSandboxBindingAsync(
        Guid taskId,
        Guid runId,
        string volumeId,
        string sandboxId,
        CancellationToken cancellationToken)
    {
        await unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                var now = DateTimeOffset.UtcNow;

                await uow.AgentTasks
                    .UpdatePvcNameAsync(taskId, volumeId, now, cancellationToken)
                    .ConfigureAwait(false);

                await uow.TaskRuns
                    .UpdateSandboxNamesAsync(runId, sandboxId, volumeId, cancellationToken)
                    .ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }
}
