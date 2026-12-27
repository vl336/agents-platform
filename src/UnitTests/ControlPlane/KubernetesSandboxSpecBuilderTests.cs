using ControlPlane.Orchestration;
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
            EphemeralStorageLimit = "2Gi"
        };

        var request = new StartSandboxRequest(
            TaskId: taskId,
            RunId: runId,
            ExistingPvcName: null,
            ProxyProfile: "default",
            ProxyPort: 10801,
            HarnessType: HarnessType.Mock,
            AuthToken: "super-secret-runner-token");

        var pod = KubernetesSandboxSpecBuilder.BuildPod(podName, pvcName, secretName, request, options);

        Assert.Equal("agent-sandboxes", pod.Metadata.NamespaceProperty);
        Assert.Equal("default", pod.Metadata.Labels[SandboxResourceNames.ProxyProfileLabel]);
        Assert.Equal(pvcName, pod.Metadata.Labels[SandboxResourceNames.PvcNameLabel]);

        Assert.Equal("Never", pod.Spec.RestartPolicy);
        Assert.False(pod.Spec.AutomountServiceAccountToken);
        Assert.False(pod.Spec.EnableServiceLinks);

        Assert.True(pod.Spec.SecurityContext.RunAsNonRoot);
        Assert.Equal(10001L, pod.Spec.SecurityContext.RunAsUser);
        Assert.Equal(10001L, pod.Spec.SecurityContext.RunAsGroup);
        Assert.Equal(10001L, pod.Spec.SecurityContext.FsGroup);
        Assert.Equal("RuntimeDefault", pod.Spec.SecurityContext.SeccompProfile.Type);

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

        var proxyEnv = Assert.Single(container.Env, e => e.Name == "PROXY_URL");
        Assert.Equal("http://sing-box.proxy-system.svc.cluster.local:10801", proxyEnv.Value);

        Assert.Contains(container.VolumeMounts, m => m.Name == "workspace" && m.MountPath == "/workspace");
        Assert.Contains(pod.Spec.Volumes, v => v.Name == "workspace" && v.PersistentVolumeClaim.ClaimName == pvcName);
    }

    [Fact]
    public void BuildPvc_SetsReadWriteOnceAndExplicitSize()
    {
        var taskId = Guid.NewGuid();
        var pvcName = SandboxResourceNames.PvcName(taskId);
        var options = new SandboxOrchestrationOptions { PvcSize = "3Gi" };

        var pvc = KubernetesSandboxSpecBuilder.BuildPvc(pvcName, taskId, options);

        Assert.Equal(pvcName, pvc.Metadata.Name);
        Assert.Equal("agent-sandboxes", pvc.Metadata.NamespaceProperty);
        Assert.Equal(["ReadWriteOnce"], pvc.Spec.AccessModes);
        Assert.Equal("3Gi", pvc.Spec.Resources.Requests["storage"].ToString());
    }

    [Fact]
    public void BuildRunSecret_StoresAuthTokenInOpaqueSecret()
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
