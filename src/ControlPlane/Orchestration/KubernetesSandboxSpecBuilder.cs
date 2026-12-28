using System.Text.RegularExpressions;
using k8s.Models;
using Shared.Protocol;

namespace ControlPlane.Orchestration;

public static partial class SandboxResourceNames
{
    public const string ManagedByLabel = "app.kubernetes.io/managed-by";
    public const string ManagedByValue = "control-plane";
    public const string PartOfLabel = "app.kubernetes.io/part-of";
    public const string PartOfValue = "agents-platform";
    public const string ComponentLabel = "app.kubernetes.io/component";
    public const string ComponentValue = "agent-sandbox";
    public const string TaskIdLabel = "agents-platform/task-id";
    public const string RunIdLabel = "agents-platform/run-id";
    public const string PvcNameLabel = "agents-platform/pvc-name";
    public const string ProxyProfileLabel = "proxy-profile";

    public const string ManagedPodsLabelSelector =
        $"{ManagedByLabel}={ManagedByValue},{ComponentLabel}={ComponentValue}";

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", RegexOptions.Compiled)]
    private static partial Regex DnsLabelRegex();

    public static string PvcName(Guid taskId) => $"agent-pvc-{taskId:N}";
    public static string PodName(Guid runId) => $"agent-run-{runId:N}";
    public static string SecretName(Guid runId) => $"agent-secret-{runId:N}";

    public static void ValidateDnsLabel(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 63 || !DnsLabelRegex().IsMatch(value))
        {
            throw new ArgumentException(
                $"Value '{value}' is not a valid Kubernetes DNS-1123 label.",
                paramName);
        }
    }
}

public static class KubernetesSandboxSpecBuilder
{
    public static V1PersistentVolumeClaim BuildPvc(
        string pvcName,
        Guid taskId,
        SandboxOrchestrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        SandboxResourceNames.ValidateDnsLabel(pvcName, nameof(pvcName));

        return new V1PersistentVolumeClaim
        {
            ApiVersion = "v1",
            Kind = "PersistentVolumeClaim",
            Metadata = new V1ObjectMeta
            {
                Name = pvcName,
                NamespaceProperty = options.Namespace,
                Labels = new Dictionary<string, string>
                {
                    [SandboxResourceNames.ManagedByLabel] = SandboxResourceNames.ManagedByValue,
                    [SandboxResourceNames.PartOfLabel] = SandboxResourceNames.PartOfValue,
                    [SandboxResourceNames.ComponentLabel] = SandboxResourceNames.ComponentValue,
                    [SandboxResourceNames.TaskIdLabel] = taskId.ToString("D")
                }
            },
            Spec = new V1PersistentVolumeClaimSpec
            {
                AccessModes = ["ReadWriteOnce"],
                StorageClassName = string.IsNullOrWhiteSpace(options.StorageClassName) ? null : options.StorageClassName,
                Resources = new V1VolumeResourceRequirements
                {
                    Requests = new Dictionary<string, ResourceQuantity>
                    {
                        ["storage"] = new ResourceQuantity(options.PvcSize)
                    }
                }
            }
        };
    }

    public static V1Secret BuildRunSecret(
        string secretName,
        Guid taskId,
        Guid runId,
        string authToken,
        SandboxOrchestrationOptions options,
        string? sessionBundleBase64 = null,
        string? gitHubToken = null,
        string? googleWorkspaceConfigJson = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(authToken);
        SandboxResourceNames.ValidateDnsLabel(secretName, nameof(secretName));

        var stringData = new Dictionary<string, string>
        {
            [ProtocolConstants.TokenEnvironmentVariable] = authToken
        };

        if (!string.IsNullOrWhiteSpace(sessionBundleBase64))
        {
            stringData[ProtocolConstants.SessionBundleEnvironmentVariable] = sessionBundleBase64;
        }

        if (!string.IsNullOrWhiteSpace(gitHubToken))
        {
            stringData[ProtocolConstants.GitHubTokenEnvironmentVariable] = gitHubToken;
        }

        if (!string.IsNullOrWhiteSpace(googleWorkspaceConfigJson))
        {
            stringData[ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable] = googleWorkspaceConfigJson;
        }

        return new V1Secret
        {
            ApiVersion = "v1",
            Kind = "Secret",
            Type = "Opaque",
            Metadata = new V1ObjectMeta
            {
                Name = secretName,
                NamespaceProperty = options.Namespace,
                Labels = new Dictionary<string, string>
                {
                    [SandboxResourceNames.ManagedByLabel] = SandboxResourceNames.ManagedByValue,
                    [SandboxResourceNames.PartOfLabel] = SandboxResourceNames.PartOfValue,
                    [SandboxResourceNames.ComponentLabel] = SandboxResourceNames.ComponentValue,
                    [SandboxResourceNames.TaskIdLabel] = taskId.ToString("D"),
                    [SandboxResourceNames.RunIdLabel] = runId.ToString("D")
                }
            },
            StringData = stringData
        };
    }

    public static V1Pod BuildPod(
        string podName,
        string pvcName,
        string secretName,
        StartSandboxRequest request,
        SandboxOrchestrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        SandboxResourceNames.ValidateDnsLabel(podName, nameof(podName));
        SandboxResourceNames.ValidateDnsLabel(pvcName, nameof(pvcName));
        SandboxResourceNames.ValidateDnsLabel(secretName, nameof(secretName));
        SandboxResourceNames.ValidateDnsLabel(request.ProxyProfile, nameof(request.ProxyProfile));

        if (request.ProxyPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "ProxyPort must be between 1 and 65535.");
        }

        if (options.RunnerUid <= 0 || options.RunnerGid <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RunnerUid and RunnerGid must be > 0 (non-root).");
        }

        if (options.MaxRunDurationSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRunDurationSeconds must be > 0.");
        }

        var image = ResolveImage(request.HarnessType, options);
        var proxyUrl = $"http://{options.SingBoxHost}:{request.ProxyPort}";

        var envVars = new List<V1EnvVar>
        {
            new() { Name = "CONTROL_PLANE_URL", Value = options.ControlPlaneUrl },
            new() { Name = "RUNNER_RUN_ID", Value = request.RunId.ToString("D") },
            new() { Name = "PROXY_URL", Value = proxyUrl },
            new() { Name = "WORKSPACE_DIR", Value = "/workspace" },
            new() { Name = "HOME", Value = "/home/agent" },
            new() { Name = "TMPDIR", Value = "/tmp" },
            new()
            {
                Name = "POD_NAME",
                ValueFrom = new V1EnvVarSource
                {
                    FieldRef = new V1ObjectFieldSelector { FieldPath = "metadata.name" }
                }
            },
            new()
            {
                Name = ProtocolConstants.TokenEnvironmentVariable,
                ValueFrom = new V1EnvVarSource
                {
                    SecretKeyRef = new V1SecretKeySelector
                    {
                        Name = secretName,
                        Key = ProtocolConstants.TokenEnvironmentVariable
                    }
                }
            }
        };

        if (!string.IsNullOrWhiteSpace(request.SessionBundleBase64))
        {
            envVars.Add(new V1EnvVar
            {
                Name = ProtocolConstants.SessionBundleEnvironmentVariable,
                ValueFrom = new V1EnvVarSource
                {
                    SecretKeyRef = new V1SecretKeySelector
                    {
                        Name = secretName,
                        Key = ProtocolConstants.SessionBundleEnvironmentVariable,
                        Optional = true
                    }
                }
            });
        }

        if (!string.IsNullOrWhiteSpace(request.GitHubToken))
        {
            envVars.Add(new V1EnvVar
            {
                Name = ProtocolConstants.GitHubTokenEnvironmentVariable,
                ValueFrom = new V1EnvVarSource
                {
                    SecretKeyRef = new V1SecretKeySelector
                    {
                        Name = secretName,
                        Key = ProtocolConstants.GitHubTokenEnvironmentVariable,
                        Optional = true
                    }
                }
            });
        }

        if (!string.IsNullOrWhiteSpace(request.GoogleWorkspaceConfigJson))
        {
            envVars.Add(new V1EnvVar
            {
                Name = ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable,
                ValueFrom = new V1EnvVarSource
                {
                    SecretKeyRef = new V1SecretKeySelector
                    {
                        Name = secretName,
                        Key = ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable,
                        Optional = true
                    }
                }
            });
        }

        if (!string.IsNullOrWhiteSpace(options.EgressCheckUrl))
        {
            envVars.Add(new V1EnvVar { Name = "EGRESS_CHECK_URL", Value = options.EgressCheckUrl.Trim() });
        }

        if (!string.IsNullOrWhiteSpace(options.EgressCheckFallbackUrl))
        {
            envVars.Add(new V1EnvVar { Name = "EGRESS_CHECK_FALLBACK_URL", Value = options.EgressCheckFallbackUrl.Trim() });
        }

        if (options.EgressCheckTimeoutSeconds is > 0)
        {
            envVars.Add(new V1EnvVar
            {
                Name = "EGRESS_CHECK_TIMEOUT_SECONDS",
                Value = options.EgressCheckTimeoutSeconds.Value.ToString()
            });
        }

        return new V1Pod
        {
            ApiVersion = "v1",
            Kind = "Pod",
            Metadata = new V1ObjectMeta
            {
                Name = podName,
                NamespaceProperty = options.Namespace,
                Labels = new Dictionary<string, string>
                {
                    [SandboxResourceNames.ManagedByLabel] = SandboxResourceNames.ManagedByValue,
                    [SandboxResourceNames.PartOfLabel] = SandboxResourceNames.PartOfValue,
                    [SandboxResourceNames.ComponentLabel] = SandboxResourceNames.ComponentValue,
                    [SandboxResourceNames.TaskIdLabel] = request.TaskId.ToString("D"),
                    [SandboxResourceNames.RunIdLabel] = request.RunId.ToString("D"),
                    [SandboxResourceNames.PvcNameLabel] = pvcName,
                    [SandboxResourceNames.ProxyProfileLabel] = request.ProxyProfile
                }
            },
            Spec = new V1PodSpec
            {
                RestartPolicy = "Never",
                ActiveDeadlineSeconds = options.MaxRunDurationSeconds,
                DnsPolicy = "ClusterFirst",
                AutomountServiceAccountToken = false,
                EnableServiceLinks = false,
                SecurityContext = new V1PodSecurityContext
                {
                    RunAsNonRoot = true,
                    RunAsUser = options.RunnerUid,
                    RunAsGroup = options.RunnerGid,
                    FsGroup = options.RunnerGid,
                    FsGroupChangePolicy = "OnRootMismatch",
                    SeccompProfile = new V1SeccompProfile
                    {
                        Type = "RuntimeDefault"
                    }
                },
                Containers =
                [
                    new V1Container
                    {
                        Name = "runner",
                        Image = image,
                        ImagePullPolicy = options.ImagePullPolicy,
                        SecurityContext = new V1SecurityContext
                        {
                            AllowPrivilegeEscalation = false,
                            ReadOnlyRootFilesystem = true,
                            Capabilities = new V1Capabilities
                            {
                                Drop = ["ALL"]
                            }
                        },
                        Resources = new V1ResourceRequirements
                        {
                            Requests = new Dictionary<string, ResourceQuantity>
                            {
                                ["cpu"] = new ResourceQuantity(options.CpuRequest),
                                ["memory"] = new ResourceQuantity(options.MemoryRequest),
                                ["ephemeral-storage"] = new ResourceQuantity(options.EphemeralStorageRequest)
                            },
                            Limits = new Dictionary<string, ResourceQuantity>
                            {
                                ["cpu"] = new ResourceQuantity(options.CpuLimit),
                                ["memory"] = new ResourceQuantity(options.MemoryLimit),
                                ["ephemeral-storage"] = new ResourceQuantity(options.EphemeralStorageLimit)
                            }
                        },
                        Env = envVars,
                        VolumeMounts =
                        [
                            new V1VolumeMount { Name = "workspace", MountPath = "/workspace" },
                            new V1VolumeMount { Name = "tmp", MountPath = "/tmp" },
                            new V1VolumeMount { Name = "home", MountPath = "/home/agent" }
                        ]
                    }
                ],
                Volumes =
                [
                    new V1Volume
                    {
                        Name = "workspace",
                        PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource
                        {
                            ClaimName = pvcName
                        }
                    },
                    new V1Volume
                    {
                        Name = "tmp",
                        EmptyDir = new V1EmptyDirVolumeSource
                        {
                            SizeLimit = new ResourceQuantity(options.TmpSizeLimit)
                        }
                    },
                    new V1Volume
                    {
                        Name = "home",
                        EmptyDir = new V1EmptyDirVolumeSource
                        {
                            SizeLimit = new ResourceQuantity(options.HomeSizeLimit)
                        }
                    }
                ]
            }
        };
    }

    private static string ResolveImage(HarnessType harnessType, SandboxOrchestrationOptions options) =>
        harnessType switch
        {
            HarnessType.Mock => options.BaseRunnerImage,
            HarnessType.Agy => options.AgyRunnerImage,
            _ => throw new ArgumentOutOfRangeException(nameof(harnessType), harnessType, "Unsupported harness type.")
        };
}
