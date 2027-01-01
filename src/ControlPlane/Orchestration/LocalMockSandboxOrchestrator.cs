using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Orchestration;

/// <summary>
/// In-memory sandbox orchestrator for local Aspire / dev execution without a Kubernetes cluster.
/// </summary>
public sealed class LocalMockSandboxOrchestrator(
    ILogger<LocalMockSandboxOrchestrator> logger) : ISandboxOrchestrator
{
    private readonly ConcurrentDictionary<Guid, SandboxObservedState> _activeSandboxes = new();

    public Task<StartedSandbox> StartSandboxAsync(
        StartSandboxRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var volumeId = string.IsNullOrWhiteSpace(request.ExistingVolumeId)
            ? SandboxResourceNames.PvcName(request.TaskId)
            : request.ExistingVolumeId.Trim();
        var sandboxId = SandboxResourceNames.PodName(request.RunId);
        var secretName = SandboxResourceNames.SecretName(request.RunId);

        _activeSandboxes[request.RunId] = new SandboxObservedState(
            SandboxId: sandboxId,
            RunId: request.RunId,
            TaskId: request.TaskId,
            VolumeId: volumeId,
            Phase: "Running",
            TerminationReason: null,
            ExitCode: null,
            IsDeleting: false,
            CreatedAt: DateTimeOffset.UtcNow);

        logger.LogInformation(
            "[MockOrchestrator] Started virtual sandbox '{SandboxId}' on volume '{VolumeId}' for run {RunId}",
            sandboxId,
            volumeId,
            request.RunId);

        return Task.FromResult(new StartedSandbox(SandboxId: sandboxId, VolumeId: volumeId, SecretName: secretName));
    }

    public Task CleanupRunAsync(
        Guid runId,
        string? sandboxId = null,
        CancellationToken cancellationToken = default)
    {
        _activeSandboxes.TryRemove(runId, out _);
        logger.LogInformation("[MockOrchestrator] Cleaned up virtual sandbox for run {RunId}", runId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SandboxObservedState>> ListManagedSandboxesAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SandboxObservedState>>(_activeSandboxes.Values.ToArray());
}
