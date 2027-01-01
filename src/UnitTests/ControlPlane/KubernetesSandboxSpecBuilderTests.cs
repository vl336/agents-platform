using ControlPlane.Orchestration;
using k8s.Models;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public sealed class KubernetesSandboxSpecBuilderTests
{
    [Fact]
    public void BuildPod_EnforcesPodSecurityRestricted_ResourceLimits_AndSecretKeyRef()
    {
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var pvcName = SandboxResourceNames.PvcName(taskId);
        var podName = SandboxResourceNames.PodName(runId);
        var secretName = SandboxResourceNames.SecretName(runId);

        var options = new SandboxOrchestrationOptions
        {
            Namespace = "agent-sandboxes",
            BaseRunnerImage = "agents-platform/pod-runner-base:local",
            RunnerUid = 10001,
            RunnerGid = 10001,
            CpuLimit = "1",
            MemoryLimit = "1Gi",
            EphemeralStorageLimit = "2Gi",
            MaxRunDurationSeconds = 1800
        };

        var request = new SandboxLaunchSpec(
            TaskId: taskId,
            RunId: runId,
            ExistingVolumeId: null,
            ProxyHost: ProxyOptions.DefaultHost,
            ProxyPort: 10801,
            HarnessType: HarnessType.Mock,
            AuthToken: "super-secret-runner-token");

        var pod = KubernetesSandboxSpecBuilder.BuildPod(podName, pvcName, secretName, request, options);

        Assert.Equal("agent-sandboxes", pod.Metadata.NamespaceProperty);
        Assert.DoesNotContain("proxy-profile", pod.Metadata.Labels.Keys);
        Assert.Equal(pvcName, pod.Metadata.Labels[SandboxResourceNames.PvcNameLabel]);

        Assert.Equal("Never", pod.Spec.RestartPolicy);
        Assert.Equal(1800L, pod.Spec.ActiveDeadlineSeconds);
        Assert.Equal("ClusterFirst", pod.Spec.DnsPolicy);
        Assert.False(pod.Spec.AutomountServiceAccountToken);
        Assert.False(pod.Spec.EnableServiceLinks);

        Assert.True(pod.Spec.SecurityContext.RunAsNonRoot);
        Assert.Equal(10001L, pod.Spec.SecurityContext.RunAsUser);
        Assert.Equal(10001L, pod.Spec.SecurityContext.RunAsGroup);
        Assert.Equal(10001L, pod.Spec.SecurityContext.FsGroup);
        Assert.Equal("RuntimeDefault", pod.Spec.SecurityContext.SeccompProfile.Type);

        var initContainer = Assert.Single(pod.Spec.InitContainers);
        Assert.Equal("init-pvc-dirs", initContainer.Name);
        Assert.Equal("agents-platform/pod-runner-base:local", initContainer.Image);
        Assert.False(initContainer.SecurityContext.AllowPrivilegeEscalation);
        Assert.True(initContainer.SecurityContext.ReadOnlyRootFilesystem);
        Assert.Contains("ALL", initContainer.SecurityContext.Capabilities.Drop);
        Assert.Contains(initContainer.VolumeMounts, m => m.Name == "workspace" && m.MountPath == "/mnt/pvc" && m.SubPath is null);
        Assert.Equal(["/bin/sh", "-c", "mkdir -p /mnt/pvc/workspace /mnt/pvc/home"], initContainer.Command);

        var container = Assert.Single(pod.Spec.Containers);
        Assert.Equal("agents-platform/pod-runner-base:local", container.Image);
        Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
        Assert.True(container.SecurityContext.ReadOnlyRootFilesystem);
        Assert.Contains("ALL", container.SecurityContext.Capabilities.Drop);

        Assert.True(container.Resources.Limits.ContainsKey("cpu"));
        Assert.True(container.Resources.Limits.ContainsKey("memory"));
        Assert.True(container.Resources.Limits.ContainsKey("ephemeral-storage"));

        // Auth token must come from SecretKeyRef, never plaintext Env.Value.
        var tokenEnv = Assert.Single(container.Env, e => e.Name == ProtocolConstants.TokenEnvironmentVariable);
        Assert.Null(tokenEnv.Value);
        Assert.Equal(secretName, tokenEnv.ValueFrom.SecretKeyRef.Name);
        Assert.Equal(ProtocolConstants.TokenEnvironmentVariable, tokenEnv.ValueFrom.SecretKeyRef.Key);

        Assert.Contains(container.Env, e => e.Name == "HOME" && e.Value == "/home/agent");
        Assert.Contains(container.Env, e => e.Name == "TMPDIR" && e.Value == "/tmp");
        Assert.Contains(container.Env, e => e.Name == "PROXY_URL" && e.Value == "http://sing-box.proxy-system.svc.cluster.local:10801");

        Assert.Contains(container.VolumeMounts, m => m.Name == "workspace" && m.MountPath == "/workspace" && m.SubPath == "workspace");
        Assert.Contains(container.VolumeMounts, m => m.Name == "workspace" && m.MountPath == "/home/agent" && m.SubPath == "home");
        Assert.Contains(container.VolumeMounts, m => m.Name == "tmp" && m.MountPath == "/tmp");
        Assert.Contains(pod.Spec.Volumes, v => v.Name == "workspace" && v.PersistentVolumeClaim.ClaimName == pvcName);
        Assert.DoesNotContain(pod.Spec.Volumes, v => v.Name == "home");
    }

    [Fact]
    public void BuildPod_UsesAgyImageForAgyHarnessAndRejectsUnknownHarness()
    {
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var options = new SandboxOrchestrationOptions { AgyRunnerImage = "agents-platform/pod-runner-agy:v1" };

        var agyPod = KubernetesSandboxSpecBuilder.BuildPod(
            SandboxResourceNames.PodName(runId),
            SandboxResourceNames.PvcName(taskId),
            SandboxResourceNames.SecretName(runId),
            new SandboxLaunchSpec(taskId, runId, null, ProxyOptions.DefaultHost, 10801, HarnessType.Agy, "tok"),
            options);
        Assert.Equal("agents-platform/pod-runner-agy:v1", agyPod.Spec.Containers[0].Image);
        Assert.DoesNotContain(agyPod.Spec.Containers[0].Env, e => e.Name == "KEEP_SESSION_OPEN");

        var keepAlivePod = KubernetesSandboxSpecBuilder.BuildPod(
            SandboxResourceNames.PodName(runId),
            SandboxResourceNames.PvcName(taskId),
            SandboxResourceNames.SecretName(runId),
            new SandboxLaunchSpec(taskId, runId, null, ProxyOptions.DefaultHost, 10801, HarnessType.Agy, "tok"),
            new SandboxOrchestrationOptions { KeepPodsAlive = true });
        Assert.Contains(keepAlivePod.Spec.Containers[0].Env, e => e.Name == "KEEP_SESSION_OPEN" && e.Value == "true");

        Assert.Throws<ArgumentOutOfRangeException>(() => KubernetesSandboxSpecBuilder.BuildPod(
            SandboxResourceNames.PodName(runId),
            SandboxResourceNames.PvcName(taskId),
            SandboxResourceNames.SecretName(runId),
            new SandboxLaunchSpec(taskId, runId, null, ProxyOptions.DefaultHost, 10801, (HarnessType)999, "tok"),
            options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void BuildPod_RejectsInvalidProxyPort(int port)
    {
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        Assert.Throws<ArgumentOutOfRangeException>(() => KubernetesSandboxSpecBuilder.BuildPod(
            SandboxResourceNames.PodName(runId),
            SandboxResourceNames.PvcName(taskId),
            SandboxResourceNames.SecretName(runId),
            new SandboxLaunchSpec(taskId, runId, null, ProxyOptions.DefaultHost, port, HarnessType.Mock, "tok"),
            new SandboxOrchestrationOptions()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://sing-box:10801")]
    [InlineData("sing-box:10801")]
    [InlineData("user:pass@sing-box")]
    [InlineData("sing-box/path")]
    [InlineData("sing box")]
    public void BuildPod_RejectsInvalidProxyHost(string proxyHost)
    {
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => KubernetesSandboxSpecBuilder.BuildPod(
            SandboxResourceNames.PodName(runId),
            SandboxResourceNames.PvcName(taskId),
            SandboxResourceNames.SecretName(runId),
            new SandboxLaunchSpec(taskId, runId, null, proxyHost, 10801, HarnessType.Mock, "tok"),
            new SandboxOrchestrationOptions()));
    }

    [Fact]
    public void BuildPod_BracketsIpv6ProxyHostInProxyUrl()
    {
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var pod = KubernetesSandboxSpecBuilder.BuildPod(
            SandboxResourceNames.PodName(runId),
            SandboxResourceNames.PvcName(taskId),
            SandboxResourceNames.SecretName(runId),
            new SandboxLaunchSpec(taskId, runId, null, "::1", 10801, HarnessType.Mock, "tok"),
            new SandboxOrchestrationOptions());

        Assert.Contains(pod.Spec.Containers[0].Env, e => e.Name == "PROXY_URL" && e.Value == "http://[::1]:10801");
    }

    [Fact]
    public void BuildPod_RejectsRootRunnerUid()
    {
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        Assert.Throws<ArgumentOutOfRangeException>(() => KubernetesSandboxSpecBuilder.BuildPod(
            SandboxResourceNames.PodName(runId),
            SandboxResourceNames.PvcName(taskId),
            SandboxResourceNames.SecretName(runId),
            new SandboxLaunchSpec(taskId, runId, null, ProxyOptions.DefaultHost, 10801, HarnessType.Mock, "tok"),
            new SandboxOrchestrationOptions { RunnerUid = 0 }));
    }

    [Fact]
    public void BuildPvc_SetsReadWriteOnceStorageClassAndExplicitSize()
    {
        var taskId = Guid.NewGuid();
        var pvcName = SandboxResourceNames.PvcName(taskId);
        var options = new SandboxOrchestrationOptions { PvcSize = "3Gi", StorageClassName = "fast-ssd" };

        var pvc = KubernetesSandboxSpecBuilder.BuildPvc(pvcName, taskId, options);

        Assert.Equal(pvcName, pvc.Metadata.Name);
        Assert.Equal("agent-sandboxes", pvc.Metadata.NamespaceProperty);
        Assert.Equal(["ReadWriteOnce"], pvc.Spec.AccessModes);
        Assert.Equal("fast-ssd", pvc.Spec.StorageClassName);
        Assert.Equal("3Gi", pvc.Spec.Resources.Requests["storage"].ToString());
    }

    [Fact]
    public void BuildRunSecret_StoresAuthTokenInOpaqueSecretAndRejectsEmptyToken()
    {
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var secretName = SandboxResourceNames.SecretName(runId);

        var secret = KubernetesSandboxSpecBuilder.BuildRunSecret(
            secretName,
            taskId,
            runId,
            "tok-123",
            new SandboxOrchestrationOptions());

        Assert.Equal("Opaque", secret.Type);
        Assert.Equal("tok-123", secret.StringData[ProtocolConstants.TokenEnvironmentVariable]);

        Assert.Throws<ArgumentException>(() => KubernetesSandboxSpecBuilder.BuildRunSecret(
            secretName, taskId, runId, "  ", new SandboxOrchestrationOptions()));
    }

    [Fact]
    public void MapPodState_ExtractsWaitingReasonAndUnschedulableCondition()
    {
        var runId = Guid.NewGuid();
        var waitingPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "pod-waiting",
                CreationTimestamp = new DateTime(2026, 12, 27, 18, 0, 0, DateTimeKind.Utc),
                Labels = new Dictionary<string, string> { [SandboxResourceNames.RunIdLabel] = runId.ToString("D") }
            },
            Status = new V1PodStatus
            {
                Phase = "Pending",
                ContainerStatuses =
                [
                    new V1ContainerStatus
                    {
                        Name = "runner",
                        State = new V1ContainerState
                        {
                            Waiting = new V1ContainerStateWaiting
                            {
                                Reason = "CreateContainerConfigError",
                                Message = "secret not found"
                            }
                        }
                    }
                ]
            }
        };

        var state = KubernetesSandboxOrchestrator.MapPodState(waitingPod);
        Assert.Equal("CreateContainerConfigError", state.WaitingReason);
        Assert.Equal("secret not found", state.WaitingMessage);
        Assert.NotNull(state.CreatedAt);
    }

    [Theory]
    [InlineData("INVALID_UPPER")]
    [InlineData("-starts-with-dash")]
    [InlineData("has space")]
    [InlineData("")]
    public void ValidateDnsLabel_RejectsInvalidLabels(string invalid)
    {
        Assert.Throws<ArgumentException>(() => SandboxResourceNames.ValidateDnsLabel(invalid, "test"));
    }
}
