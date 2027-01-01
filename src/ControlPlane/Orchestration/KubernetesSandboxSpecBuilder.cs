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
        string? gitHubToken = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(authToken);
        SandboxResourceNames.ValidateDnsLabel(secretName, nameof(secretName));

        var stringData = new Dictionary<string, string>
        {
            [ProtocolConstants.TokenEnvironmentVariable] = authToken
        };

        if (!string.IsNullOrWhiteSpace(gitHubToken))
        {
            stringData[ProtocolConstants.GitHubTokenEnvironmentVariable] = gitHubToken;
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
        SandboxLaunchSpec spec,
        SandboxOrchestrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(options);
        SandboxResourceNames.ValidateDnsLabel(podName, nameof(podName));
        SandboxResourceNames.ValidateDnsLabel(pvcName, nameof(pvcName));
        SandboxResourceNames.ValidateDnsLabel(secretName, nameof(secretName));

        if (!ProxyOptions.IsValidHost(spec.ProxyHost))
        {
            throw new ArgumentException("ProxyHost must be a valid hostname or IP address.", nameof(spec));
        }

        if (spec.ProxyPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(spec), "ProxyPort must be between 1 and 65535.");
        }

        if (options.RunnerUid <= 0 || options.RunnerGid <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RunnerUid and RunnerGid must be > 0 (non-root).");
        }

        if (options.MaxRunDurationSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRunDurationSeconds must be > 0.");
        }

        var image = ResolveImage(spec.HarnessType, options);
        var proxyUrl = ProxyOptions.FormatProxyUrl(spec.ProxyHost, spec.ProxyPort);

        var envVars = new List<V1EnvVar>
        {
            new() { Name = "CONTROL_PLANE_URL", Value = options.ControlPlaneUrl },
            new() { Name = "RUNNER_RUN_ID", Value = spec.RunId.ToString("D") },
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

        if (!string.IsNullOrWhiteSpace(spec.GitHubToken))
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

        if (!string.IsNullOrWhiteSpace(options.EgressCheckUrl))
        {
            envVars.Add(new V1EnvVar { Name = "EGRESS_CHECK_URL", Value = options.EgressCheckUrl.Trim() });
        }

        if (!string.IsNullOrWhiteSpace(options.EgressCheckFallbackUrl))
        {
            envVars.Add(new V1EnvVar { Name = "EGRESS_CHECK_FALLBACK_URL", Value = options.EgressCheckFallbackUrl.Trim() });
        }

        if (options.KeepPodsAlive)
        {
            envVars.Add(new V1EnvVar { Name = "KEEP_SESSION_OPEN", Value = "true" });
        }

        if (options.EgressCheckTimeoutSeconds is > 0)
        {
            envVars.Add(new V1EnvVar
            {
                Name = "EGRESS_CHECK_TIMEOUT_SECONDS",
                Value = options.EgressCheckTimeoutSeconds.Value.ToString()
            });
        }

        var volumeMounts = new List<V1VolumeMount>
        {
            new() { Name = "workspace", MountPath = "/workspace", SubPath = "workspace" },
            new() { Name = "workspace", MountPath = "/home/agent", SubPath = "home" },
            new() { Name = "tmp", MountPath = "/tmp" }
        };

        var volumes = new List<V1Volume>
        {
            new()
            {
                Name = "workspace",
                PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource
                {
                    ClaimName = pvcName
                }
            },
            new()
            {
                Name = "tmp",
                EmptyDir = new V1EmptyDirVolumeSource
                {
                    SizeLimit = new ResourceQuantity(options.TmpSizeLimit)
                }
            }
        };

        if (!string.IsNullOrWhiteSpace(options.CustomCaConfigMapName))
        {
            var caKey = string.IsNullOrWhiteSpace(options.CustomCaCertKey)
                ? "ca.crt"
                : options.CustomCaCertKey.Trim();
            const string caMountDir = "/etc/ssl/custom";
            var caFilePath = $"{caMountDir}/{caKey}";

            volumes.Add(new V1Volume
            {
                Name = "custom-ca",
                ConfigMap = new V1ConfigMapVolumeSource
                {
                    Name = options.CustomCaConfigMapName.Trim(),
                    Items =
                    [
                        new V1KeyToPath { Key = caKey, Path = caKey }
                    ]
                }
            });

            volumeMounts.Add(new V1VolumeMount
            {
                Name = "custom-ca",
                MountPath = caMountDir,
                ReadOnlyProperty = true
            });

            envVars.Add(new V1EnvVar
            {
                Name = "SSL_CERT_FILE",
                Value = caFilePath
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
                    [SandboxResourceNames.TaskIdLabel] = spec.TaskId.ToString("D"),
                    [SandboxResourceNames.RunIdLabel] = spec.RunId.ToString("D"),
                    [SandboxResourceNames.PvcNameLabel] = pvcName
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
                InitContainers =
                [
                    new V1Container
                    {
                        Name = "init-pvc-dirs",
                        Image = image,
                        ImagePullPolicy = options.ImagePullPolicy,
                        Command = ["/bin/sh", "-c", "mkdir -p /mnt/pvc/workspace /mnt/pvc/home"],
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
                                ["cpu"] = new ResourceQuantity("50m"),
                                ["memory"] = new ResourceQuantity("32Mi"),
                                ["ephemeral-storage"] = new ResourceQuantity("16Mi")
                            },
                            Limits = new Dictionary<string, ResourceQuantity>
                            {
                                ["cpu"] = new ResourceQuantity("200m"),
                                ["memory"] = new ResourceQuantity("128Mi"),
                                ["ephemeral-storage"] = new ResourceQuantity("64Mi")
                            }
                        },
                        VolumeMounts =
                        [
                            new V1VolumeMount { Name = "workspace", MountPath = "/mnt/pvc" }
                        ]
                    }
                ],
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
                        VolumeMounts = volumeMounts
                    }
                ],
                Volumes = volumes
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
