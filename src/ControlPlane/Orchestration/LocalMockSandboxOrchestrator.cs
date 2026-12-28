using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Orchestration;

/// <summary>
/// In-memory sandbox orchestrator for local Aspire / dev execution without a Kubernetes cluster.
/// </summary>
public sealed class LocalMockSandboxOrchestrator(
    ILogger<LocalMockSandboxOrchestrator> logger) : ISandboxOrchestrator
{
    private readonly ConcurrentDictionary<Guid, SandboxPodObservedState> _activePods = new();

    public Task<StartedSandbox> StartSandboxAsync(
        StartSandboxRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var pvcName = string.IsNullOrWhiteSpace(request.ExistingPvcName)
            ? SandboxResourceNames.PvcName(request.TaskId)
            : request.ExistingPvcName.Trim();
        var podName = SandboxResourceNames.PodName(request.RunId);
        var secretName = SandboxResourceNames.SecretName(request.RunId);

        _activePods[request.RunId] = new SandboxPodObservedState(
            PodName: podName,
            RunId: request.RunId,
            TaskId: request.TaskId,
            PvcName: pvcName,
            Phase: "Running",
            TerminationReason: null,
            ExitCode: null,
            IsDeleting: false,
            CreatedAt: DateTimeOffset.UtcNow);

        logger.LogInformation(
            "[MockOrchestrator] Started virtual sandbox '{PodName}' on PVC '{PvcName}' for run {RunId}",
            podName,
            pvcName,
            request.RunId);

        return Task.FromResult(new StartedSandbox(pvcName, podName, secretName));
    }

    public Task CleanupRunAsync(
        Guid runId,
        string? podName = null,
        CancellationToken cancellationToken = default)
    {
        _activePods.TryRemove(runId, out _);
        logger.LogInformation("[MockOrchestrator] Cleaned up virtual sandbox for run {RunId}", runId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SandboxPodObservedState>> ListManagedPodsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SandboxPodObservedState>>(_activePods.Values.ToArray());
}
