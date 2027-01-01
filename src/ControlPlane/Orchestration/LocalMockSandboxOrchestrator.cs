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
        SandboxLaunchSpec spec,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var volumeId = string.IsNullOrWhiteSpace(spec.ExistingVolumeId)
            ? SandboxResourceNames.PvcName(spec.TaskId)
            : spec.ExistingVolumeId.Trim();
        var sandboxId = SandboxResourceNames.PodName(spec.RunId);
        var secretName = SandboxResourceNames.SecretName(spec.RunId);

        _activeSandboxes[spec.RunId] = new SandboxObservedState(
            SandboxId: sandboxId,
            RunId: spec.RunId,
            TaskId: spec.TaskId,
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
            spec.RunId);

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
