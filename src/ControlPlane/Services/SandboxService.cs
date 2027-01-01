using ControlPlane.Data.UnitOfWork;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace ControlPlane.Services;

public sealed record SandboxStartRequest(
    Guid TaskId,
    Guid RunId,
    string? VolumeId,
    string RepositoryUrl,
    HarnessType HarnessType);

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
    /// Starts a sandbox attached to the specified persistent volume (or creates a new volume
    /// when <see cref="SandboxStartRequest.VolumeId"/> is not provided), persisting sandbox/volume
    /// binding before launch, issuing credentials, and starting the underlying sandbox runtime.
    /// </summary>
    Task<SandboxSession> StartAsync(
        SandboxStartRequest request,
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
        SandboxStartRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var expectedSandboxId = SandboxResourceNames.PodName(request.RunId);
        var expectedVolumeId = string.IsNullOrWhiteSpace(request.VolumeId)
            ? SandboxResourceNames.PvcName(request.TaskId)
            : request.VolumeId.Trim();

        // Persist deterministic SandboxId & VolumeId BEFORE starting the sandbox so fast-starting
        // instances never race ahead of DB persistence on PodReadyEvent or RunCompletedEvent cleanup.
        await PersistSandboxBindingAsync(request.TaskId, request.RunId, expectedSandboxId, expectedVolumeId, cancellationToken)
            .ConfigureAwait(false);

        var authToken = tokenService.IssueToken(request.RunId, request.TaskId, expectedSandboxId);
        var scopedGitHubToken = gitHubTokenProvider.ResolveTokenForRepository(request.RepositoryUrl);

        var started = await sandboxOrchestrator.StartSandboxAsync(
            new StartSandboxRequest(
                TaskId: request.TaskId,
                RunId: request.RunId,
                ExistingVolumeId: expectedVolumeId,
                ProxyHost: _proxyOptions.Host,
                ProxyPort: _proxyOptions.Port,
                HarnessType: request.HarnessType,
                AuthToken: authToken,
                GitHubToken: scopedGitHubToken),
            cancellationToken).ConfigureAwait(false);

        if (!string.Equals(started.VolumeId, expectedVolumeId, StringComparison.Ordinal) ||
            !string.Equals(started.SandboxId, expectedSandboxId, StringComparison.Ordinal))
        {
            await PersistSandboxBindingAsync(request.TaskId, request.RunId, started.SandboxId, started.VolumeId, CancellationToken.None)
                .ConfigureAwait(false);
        }

        var hasGitHubToken = !string.IsNullOrWhiteSpace(scopedGitHubToken);

        logger.LogDebug(
            "Started sandbox '{SandboxId}' on volume '{VolumeId}' for task {TaskId} run {RunId} (hasGhToken={HasGhToken})",
            started.SandboxId,
            started.VolumeId,
            request.TaskId,
            request.RunId,
            hasGitHubToken);

        return new SandboxSession(
            request.TaskId,
            request.RunId,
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
        string sandboxId,
        string volumeId,
        CancellationToken cancellationToken)
    {
        await unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                var now = DateTimeOffset.UtcNow;

                await uow.AgentTasks
                    .UpdateVolumeIdAsync(taskId, volumeId, now, cancellationToken)
                    .ConfigureAwait(false);

                await uow.TaskRuns
                    .UpdateSandboxBindingAsync(runId, sandboxId, volumeId, cancellationToken)
                    .ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }
}
