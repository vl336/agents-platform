using Shared.Protocol;

namespace ControlPlane.Orchestration;

public sealed class SandboxOrchestrationOptions
{
    public const string SectionName = "Sandbox";

    /// <summary>
    /// "Mock" for local Aspire/dev runs without Kubernetes; "Kubernetes" for in-cluster/kubeconfig orchestration.
    /// </summary>
    public string Mode { get; set; } = "Mock";

    public string Namespace { get; set; } = "agent-sandboxes";

    public string BaseRunnerImage { get; set; } = "agents-platform/pod-runner-base:local";

    public string AgyRunnerImage { get; set; } = "agents-platform/pod-runner-agy:local";

    public string ImagePullPolicy { get; set; } = "IfNotPresent";

    public string ControlPlaneUrl { get; set; } = "http://control-plane.platform-control.svc.cluster.local:8080";

    public string SingBoxHost { get; set; } = "sing-box.proxy-system.svc.cluster.local";

    public string? EgressCheckUrl { get; set; }

    public string? EgressCheckFallbackUrl { get; set; }

    public int? EgressCheckTimeoutSeconds { get; set; }

    /// <summary>
    /// Optional ConfigMap name containing a custom CA certificate mounted into sandbox pods
    /// (used for hermetic E2E/test proxies; unset in production).
    /// </summary>
    public string? CustomCaConfigMapName { get; set; }

    /// <summary>
    /// File/key name inside <see cref="CustomCaConfigMapName"/>. Defaults to <c>ca.crt</c>.
    /// </summary>
    public string CustomCaCertKey { get; set; } = "ca.crt";

    public string PvcSize { get; set; } = "2Gi";

    public string? StorageClassName { get; set; }

    public long RunnerUid { get; set; } = 10001;

    public long RunnerGid { get; set; } = 10001;

    public string CpuRequest { get; set; } = "250m";

    public string CpuLimit { get; set; } = "1";

    public string MemoryRequest { get; set; } = "256Mi";

    public string MemoryLimit { get; set; } = "1Gi";

    public string EphemeralStorageRequest { get; set; } = "256Mi";

    public string EphemeralStorageLimit { get; set; } = "2Gi";

    public string TmpSizeLimit { get; set; } = "512Mi";

    public string HomeSizeLimit { get; set; } = "256Mi";

    /// <summary>
    /// Kubernetes-level upper bound (spec.activeDeadlineSeconds) on sandbox Pod execution time.
    /// </summary>
    public long MaxRunDurationSeconds { get; set; } = 3600;

    /// <summary>
    /// When true, sets KEEP_SESSION_OPEN=true on sandbox Pods so the harness stays alive between turns
    /// and accepts live follow-up messages until cancelled/stopped manually.
    /// </summary>
    public bool KeepPodsAlive { get; set; } = false;

    public TimeSpan PvcReleaseTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan PvcReleasePollInterval { get; set; } = TimeSpan.FromSeconds(1);

    public bool ReconcilerEnabled { get; set; } = true;

    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan PodStartupTimeout { get; set; } = TimeSpan.FromSeconds(ProtocolConstants.PodStartupTimeoutSeconds);

    public TimeSpan ZombieTimeout { get; set; } = TimeSpan.FromSeconds(ProtocolConstants.ZombieTimeoutSeconds);

    public TimeSpan CancelGracePeriod { get; set; } = TimeSpan.FromSeconds(ProtocolConstants.CancelGracePeriodSeconds);

    /// <summary>
    /// Grace window before declaring a newly started run's pod as POD_MISSING.
    /// </summary>
    public TimeSpan MissingPodGracePeriod { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Grace window before deleting an unmanaged/orphan pod that may still be committing in DB.
    /// </summary>
    public TimeSpan OrphanPodGracePeriod { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Optional kubeconfig context override for local integration tests against Minikube.
    /// </summary>
    public string? KubeContext { get; set; }
}

public sealed record StartSandboxRequest(
    Guid TaskId,
    Guid RunId,
    string? ExistingPvcName,
    string ProxyProfile,
    int ProxyPort,
    HarnessType HarnessType,
    string AuthToken,
    string? GitHubToken = null)
{
    public override string ToString() =>
        $"StartSandboxRequest {{ TaskId = {TaskId}, RunId = {RunId}, ExistingPvcName = {ExistingPvcName}, ProxyProfile = {ProxyProfile}, ProxyPort = {ProxyPort}, HarnessType = {HarnessType}, AuthToken = [REDACTED], HasGitHubToken = {!string.IsNullOrWhiteSpace(GitHubToken)} }}";
}

public sealed record StartedSandbox(
    string PvcName,
    string PodName,
    string SecretName);

public sealed record SandboxPodObservedState(
    string PodName,
    Guid? RunId,
    Guid? TaskId,
    string? PvcName,
    string Phase,
    string? TerminationReason,
    int? ExitCode,
    bool IsDeleting,
    DateTimeOffset? CreatedAt = null,
    string? WaitingReason = null,
    string? WaitingMessage = null);

public interface ISandboxOrchestrator
{
    Task<StartedSandbox> StartSandboxAsync(
        StartSandboxRequest request,
        CancellationToken cancellationToken = default);

    Task CleanupRunAsync(
        Guid runId,
        string? podName = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SandboxPodObservedState>> ListManagedPodsAsync(
        CancellationToken cancellationToken = default);
}
