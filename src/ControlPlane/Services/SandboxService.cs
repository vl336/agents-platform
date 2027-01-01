using ControlPlane.Data.UnitOfWork;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace ControlPlane.Services;

public sealed record SandboxStartRequest(
    Guid AgentTaskId,
    Guid TaskRunId,
    string? VolumeId,
    HarnessType HarnessType);

public sealed record SandboxSession(
    Guid AgentTaskId,
    Guid TaskRunId,
    string SandboxId,
    string VolumeId,
    string AuthToken,
    bool HasGitHubToken = false)
{
    public override string ToString() =>
        $"SandboxSession {{ AgentTaskId = {AgentTaskId}, TaskRunId = {TaskRunId}, SandboxId = {SandboxId}, VolumeId = {VolumeId}, AuthToken = [REDACTED], HasGitHubToken = {HasGitHubToken} }}";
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
    /// Stops the active sandbox instance for the given task run, closing any active runner channel
    /// and cleaning up ephemeral runtime resources while preserving the task's persistent volume.
    /// </summary>
    Task StopAsync(
        Guid taskRunId,
        CancellationToken cancellationToken = default);
}

internal sealed class SandboxService(
    IUnitOfWorkFactory<IControlPlaneUnitOfWork> unitOfWorkFactory,
    ISandboxOrchestrator sandboxOrchestrator,
    IRunnerTokenService tokenService,
    RunnerConnectionRegistry connectionRegistry,
    IOptions<ProxyOptions> proxyOptionsAccessor,
    IConfiguration configuration,
    ILogger<SandboxService> logger) : ISandboxService
{
    private readonly ProxyOptions _proxyOptions = proxyOptionsAccessor.Value;

    public async Task<SandboxSession> StartAsync(
        SandboxStartRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var expectedSandboxId = SandboxResourceNames.PodName(request.TaskRunId);
        var expectedVolumeId = string.IsNullOrWhiteSpace(request.VolumeId)
            ? SandboxResourceNames.PvcName(request.AgentTaskId)
            : request.VolumeId.Trim();

        // Persist deterministic SandboxId & VolumeId BEFORE starting the sandbox so fast-starting
        // instances never race ahead of DB persistence on PodReadyEvent or RunCompletedEvent cleanup.
        await PersistSandboxBindingAsync(request.AgentTaskId, request.TaskRunId, expectedSandboxId, expectedVolumeId, cancellationToken)
            .ConfigureAwait(false);

        var authToken = tokenService.IssueToken(request.TaskRunId, request.AgentTaskId, expectedSandboxId);
        var rawGitHubToken = configuration["GITHUB_SANDBOX_TOKEN"];
        var gitHubToken = string.IsNullOrWhiteSpace(rawGitHubToken) ? null : rawGitHubToken.Trim();

        var started = await sandboxOrchestrator.StartSandboxAsync(
            new SandboxLaunchSpec(
                TaskId: request.AgentTaskId,
                RunId: request.TaskRunId,
                ExistingVolumeId: expectedVolumeId,
                ProxyHost: _proxyOptions.Host,
                ProxyPort: _proxyOptions.Port,
                HarnessType: request.HarnessType,
                AuthToken: authToken,
                GitHubToken: gitHubToken),
            cancellationToken).ConfigureAwait(false);

        if (!string.Equals(started.VolumeId, expectedVolumeId, StringComparison.Ordinal) ||
            !string.Equals(started.SandboxId, expectedSandboxId, StringComparison.Ordinal))
        {
            await PersistSandboxBindingAsync(request.AgentTaskId, request.TaskRunId, started.SandboxId, started.VolumeId, CancellationToken.None)
                .ConfigureAwait(false);
        }

        var hasGitHubToken = gitHubToken is not null;

        logger.LogDebug(
            "Started sandbox '{SandboxId}' on volume '{VolumeId}' for task {AgentTaskId} run {TaskRunId} (hasGhToken={HasGhToken})",
            started.SandboxId,
            started.VolumeId,
            request.AgentTaskId,
            request.TaskRunId,
            hasGitHubToken);

        return new SandboxSession(
            request.AgentTaskId,
            request.TaskRunId,
            started.SandboxId,
            started.VolumeId,
            authToken,
            hasGitHubToken);
    }

    public async Task StopAsync(
        Guid taskRunId,
        CancellationToken cancellationToken = default)
    {
        connectionRegistry.CloseRun(taskRunId, abortActiveConnection: true);
        await sandboxOrchestrator
            .CleanupRunAsync(taskRunId, SandboxResourceNames.PodName(taskRunId), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task PersistSandboxBindingAsync(
        Guid agentTaskId,
        Guid taskRunId,
        string sandboxId,
        string volumeId,
        CancellationToken cancellationToken)
    {
        await unitOfWorkFactory.ExecuteAsync(
            async uow =>
            {
                var now = DateTimeOffset.UtcNow;

                await uow.AgentTasks
                    .UpdateVolumeIdAsync(agentTaskId, volumeId, now, cancellationToken)
                    .ConfigureAwait(false);

                await uow.TaskRuns
                    .UpdateSandboxBindingAsync(taskRunId, sandboxId, volumeId, cancellationToken)
                    .ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }
}
