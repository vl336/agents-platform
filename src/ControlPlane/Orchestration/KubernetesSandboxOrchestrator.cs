using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Orchestration;

/// <summary>
/// Manages per-task PVCs, per-run Secrets, and Pod Security: restricted agent Pods
/// strictly inside the configured <c>agent-sandboxes</c> namespace.
/// </summary>
public sealed class KubernetesSandboxOrchestrator(
    IKubernetes kubernetes,
    IOptions<SandboxOrchestrationOptions> optionsAccessor,
    ILogger<KubernetesSandboxOrchestrator> logger,
    TimeProvider? timeProvider = null) : ISandboxOrchestrator
{
    private readonly IKubernetes _kubernetes = kubernetes ?? throw new ArgumentNullException(nameof(kubernetes));
    private readonly SandboxOrchestrationOptions _options =
        (optionsAccessor ?? throw new ArgumentNullException(nameof(optionsAccessor))).Value;
    private readonly ILogger<KubernetesSandboxOrchestrator> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<StartedSandbox> StartSandboxAsync(
        StartSandboxRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var pvcName = string.IsNullOrWhiteSpace(request.ExistingPvcName)
            ? SandboxResourceNames.PvcName(request.TaskId)
            : request.ExistingPvcName.Trim();
        var podName = SandboxResourceNames.PodName(request.RunId);
        var secretName = SandboxResourceNames.SecretName(request.RunId);

        await EnsurePvcExistsAsync(pvcName, request.TaskId, cancellationToken).ConfigureAwait(false);
        await WaitForPvcReleaseAsync(pvcName, cancellationToken).ConfigureAwait(false);
        await CreateRunSecretAsync(
            secretName,
            request.TaskId,
            request.RunId,
            request.AuthToken,
            request.SessionBundleBase64,
            request.GitHubToken,
            request.GoogleWorkspaceConfigJson,
            cancellationToken).ConfigureAwait(false);

        try
        {
            var pod = KubernetesSandboxSpecBuilder.BuildPod(podName, pvcName, secretName, request, _options);
            await _kubernetes.CoreV1.CreateNamespacedPodAsync(
                pod,
                _options.Namespace,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Created sandbox Pod '{PodName}' in namespace '{Namespace}' on PVC '{PvcName}' (profile '{ProxyProfile}')",
                podName,
                _options.Namespace,
                pvcName,
                request.ProxyProfile);

            return new StartedSandbox(pvcName, podName, secretName);
        }
        catch
        {
            // Best-effort rollback of the per-run secret without masking the original pod creation error.
            try
            {
                await DeleteSecretIgnoreNotFoundAsync(secretName, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(
                    cleanupEx,
                    "Failed to roll back Secret '{SecretName}' after Pod creation failure.",
                    secretName);
            }

            throw;
        }
    }

    public async Task CleanupRunAsync(
        Guid runId,
        string? podName = null,
        CancellationToken cancellationToken = default)
    {
        var effectivePodName = string.IsNullOrWhiteSpace(podName)
            ? SandboxResourceNames.PodName(runId)
            : podName.Trim();
        var secretName = SandboxResourceNames.SecretName(runId);

        List<Exception>? errors = null;

        try
        {
            await DeletePodIgnoreNotFoundAsync(effectivePodName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            (errors ??= []).Add(ex);
        }

        try
        {
            await DeleteSecretIgnoreNotFoundAsync(secretName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            (errors ??= []).Add(ex);
        }

        if (errors is { Count: 1 })
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        }

        if (errors is { Count: > 1 })
        {
            throw new AggregateException($"Failed to clean up sandbox run {runId}.", errors);
        }
    }

    public async Task<IReadOnlyList<SandboxPodObservedState>> ListManagedPodsAsync(
        CancellationToken cancellationToken = default)
    {
        var podList = await _kubernetes.CoreV1.ListNamespacedPodAsync(
            _options.Namespace,
            labelSelector: SandboxResourceNames.ManagedPodsLabelSelector,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var result = new List<SandboxPodObservedState>(podList.Items.Count);
        foreach (var pod in podList.Items)
        {
            result.Add(MapPodState(pod));
        }

        return result;
    }

    private async Task EnsurePvcExistsAsync(
        string pvcName,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        try
        {
            var pvc = KubernetesSandboxSpecBuilder.BuildPvc(pvcName, taskId, _options);
            await _kubernetes.CoreV1.CreateNamespacedPersistentVolumeClaimAsync(
                pvc,
                _options.Namespace,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Created PVC '{PvcName}' ({PvcSize}) in namespace '{Namespace}' for task {TaskId}",
                pvcName,
                _options.PvcSize,
                _options.Namespace,
                taskId);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
        {
            _logger.LogDebug("Reusing existing PVC '{PvcName}' in namespace '{Namespace}'", pvcName, _options.Namespace);
        }
    }

    private async Task WaitForPvcReleaseAsync(string pvcName, CancellationToken cancellationToken)
    {
        var deadline = _timeProvider.GetUtcNow() + _options.PvcReleaseTimeout;

        while (true)
        {
            var podList = await _kubernetes.CoreV1.ListNamespacedPodAsync(
                _options.Namespace,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var mountingPods = podList.Items
                .Where(p => PodMountsPvc(p, pvcName))
                .ToArray();

            if (mountingPods.Length == 0)
            {
                return;
            }

            // Proactively delete any already-finished pods (and their per-run secrets) still referencing this RWO PVC.
            foreach (var pod in mountingPods)
            {
                var phase = pod.Status?.Phase;
                if (pod.Metadata?.DeletionTimestamp is null &&
                    (string.Equals(phase, "Succeeded", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(phase, "Failed", StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.LogInformation(
                        "Deleting finished Pod '{PodName}' ({Phase}) still attached to PVC '{PvcName}'",
                        pod.Metadata?.Name,
                        phase,
                        pvcName);

                    if (!string.IsNullOrWhiteSpace(pod.Metadata?.Name))
                    {
                        await DeletePodIgnoreNotFoundAsync(pod.Metadata.Name, cancellationToken).ConfigureAwait(false);
                    }

                    if (pod.Metadata?.Labels is not null &&
                        pod.Metadata.Labels.TryGetValue(SandboxResourceNames.RunIdLabel, out var runRaw) &&
                        Guid.TryParse(runRaw, out var oldRunId))
                    {
                        await DeleteSecretIgnoreNotFoundAsync(SandboxResourceNames.SecretName(oldRunId), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }

            if (_timeProvider.GetUtcNow() >= deadline)
            {
                var blockingNames = string.Join(", ", mountingPods.Select(p => p.Metadata?.Name ?? "unknown"));
                throw new TimeoutException(
                    $"PVC '{pvcName}' is still mounted by pod(s) [{blockingNames}] after {_options.PvcReleaseTimeout.TotalSeconds:0}s (Multi-Attach guard).");
            }

            await Task.Delay(_options.PvcReleasePollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CreateRunSecretAsync(
        string secretName,
        Guid taskId,
        Guid runId,
        string authToken,
        string? sessionBundleBase64,
        string? gitHubToken,
        string? googleWorkspaceConfigJson,
        CancellationToken cancellationToken)
    {
        var secret = KubernetesSandboxSpecBuilder.BuildRunSecret(
            secretName,
            taskId,
            runId,
            authToken,
            _options,
            sessionBundleBase64,
            gitHubToken,
            googleWorkspaceConfigJson);

        try
        {
            await _kubernetes.CoreV1.CreateNamespacedSecretAsync(
                secret,
                _options.Namespace,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
        {
            await DeleteSecretIgnoreNotFoundAsync(secretName, cancellationToken).ConfigureAwait(false);
            await _kubernetes.CoreV1.CreateNamespacedSecretAsync(
                secret,
                _options.Namespace,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DeletePodIgnoreNotFoundAsync(string podName, CancellationToken cancellationToken)
    {
        try
        {
            await _kubernetes.CoreV1.DeleteNamespacedPodAsync(
                podName,
                _options.Namespace,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Deleted Pod '{PodName}' in namespace '{Namespace}'", podName, _options.Namespace);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            // Already deleted.
        }
    }

    private async Task DeleteSecretIgnoreNotFoundAsync(string secretName, CancellationToken cancellationToken)
    {
        try
        {
            await _kubernetes.CoreV1.DeleteNamespacedSecretAsync(
                secretName,
                _options.Namespace,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Deleted Secret '{SecretName}' in namespace '{Namespace}'", secretName, _options.Namespace);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            // Already deleted.
        }
    }

    private static bool PodMountsPvc(V1Pod pod, string pvcName) =>
        pod.Spec?.Volumes?.Any(v =>
            string.Equals(v.PersistentVolumeClaim?.ClaimName, pvcName, StringComparison.Ordinal)) == true;

    internal static SandboxPodObservedState MapPodState(V1Pod pod)
    {
        var labels = pod.Metadata?.Labels;
        Guid? runId = labels is not null &&
                      labels.TryGetValue(SandboxResourceNames.RunIdLabel, out var runRaw) &&
                      Guid.TryParse(runRaw, out var parsedRunId)
            ? parsedRunId
            : null;
        Guid? taskId = labels is not null &&
                       labels.TryGetValue(SandboxResourceNames.TaskIdLabel, out var taskRaw) &&
                       Guid.TryParse(taskRaw, out var parsedTaskId)
            ? parsedTaskId
            : null;
        string? pvcName = pod.Spec?.Volumes?
            .Select(v => v.PersistentVolumeClaim?.ClaimName)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

        var containerStatus = pod.Status?.ContainerStatuses?.FirstOrDefault(c => c.Name == "runner")
            ?? pod.Status?.ContainerStatuses?.FirstOrDefault();

        var terminationReason = containerStatus?.State?.Terminated?.Reason
            ?? containerStatus?.LastState?.Terminated?.Reason
            ?? pod.Status?.Reason;
        var exitCode = containerStatus?.State?.Terminated?.ExitCode
            ?? containerStatus?.LastState?.Terminated?.ExitCode;

        var waitingReason = containerStatus?.State?.Waiting?.Reason;
        var waitingMessage = containerStatus?.State?.Waiting?.Message;

        if (string.IsNullOrWhiteSpace(waitingReason))
        {
            var unschedulable = pod.Status?.Conditions?.FirstOrDefault(c =>
                string.Equals(c.Type, "PodScheduled", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Status, "False", StringComparison.OrdinalIgnoreCase));
            if (unschedulable is not null)
            {
                waitingReason = unschedulable.Reason;
                waitingMessage = unschedulable.Message;
            }
        }

        DateTimeOffset? createdAt = pod.Metadata?.CreationTimestamp is { } ts
            ? new DateTimeOffset(DateTime.SpecifyKind(ts, DateTimeKind.Utc))
            : null;

        return new SandboxPodObservedState(
            PodName: pod.Metadata?.Name ?? string.Empty,
            RunId: runId,
            TaskId: taskId,
            PvcName: pvcName,
            Phase: pod.Status?.Phase ?? "Unknown",
            TerminationReason: terminationReason,
            ExitCode: exitCode,
            IsDeleting: pod.Metadata?.DeletionTimestamp is not null,
            CreatedAt: createdAt,
            WaitingReason: waitingReason,
            WaitingMessage: waitingMessage);
    }
}
