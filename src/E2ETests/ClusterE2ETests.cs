using Shared.Protocol;
using TestSupport;

namespace E2ETests;

/// <summary>
/// Full-cluster E2E contract tests on a clean Minikube + Cilium cluster.
/// Every test reads as a pure scenario; cluster orchestration, networking, and stubbing
/// live inside <see cref="MinikubeClusterFixture"/>.
/// </summary>
[Collection(MinikubeClusterCollection.Name)]
[Trait("Category", "E2E")]
public sealed class ClusterE2ETests(MinikubeClusterFixture cluster)
{
    // E2E-1: Cluster nodes, core services, and network policies are active.
    [Fact]
    public async Task Cluster_StartsWithCoreServicesAndNetworkPolicies()
    {
        var nodes = await cluster.GetNodesAsync();
        var policies = await cluster.GetActiveNetworkPoliciesAsync();

        Assert.False(string.IsNullOrWhiteSpace(nodes));
        Assert.Contains("agent-sandboxes-base", policies, StringComparison.Ordinal);
        Assert.Contains("agent-sandboxes-proxy-default", policies, StringComparison.Ordinal);
    }

    // E2E-2: Network policies enforce default-deny egress, DNS filtering, and proxy-profile isolation.
    [Fact]
    public async Task NetworkPolicy_EnforcesDefaultDenyAndProxyProfileIsolation()
    {
        Assert.False(await cluster.CanSandboxReachExternalInternetAsync());
        Assert.False(await cluster.CanSandboxResolveExternalDnsAsync());
        Assert.True(await cluster.CanSandboxResolveClusterDnsAsync());

        Assert.True(await cluster.CanSandboxReachRunnerApiAsync());
        Assert.False(await cluster.CanSandboxReachOperatorApiAsync());
        Assert.False(await cluster.CanSandboxReachPostgresAsync());

        Assert.True(await cluster.CanSandboxReachProxyAsync(withDefaultProfileLabel: true));
        Assert.False(await cluster.CanSandboxReachProxyAsync(withDefaultProfileLabel: false));
    }

    // E2E-3 & E2E-4: HTTPS egress traffic from sandbox routes strictly through the configured external proxy.
    [Fact]
    public async Task SandboxTraffic_RoutesStrictlyThroughConfiguredExternalProxy()
    {
        cluster.ResetBackendWithDefaults();

        var probe = await cluster.ProbeEgressCheckThroughProxyAsync(useHttps: true);

        Assert.True(probe.Succeeded, probe.StdErr);
        Assert.Contains(MinikubeClusterFixture.EgressCheckIp, probe.StdOut, StringComparison.Ordinal);

        ProxyRouteAssert.SawRequestTo(cluster.Backend, "/egress-ip", "egress.test.invalid");
        ProxyRouteAssert.AllRequestsCameThroughProxy(cluster.Backend);

        var proxyLogs = await cluster.ReadProxyLogsAsync();
        Assert.Contains("[PROXY_REQ]", proxyLogs, StringComparison.Ordinal);
    }

    // E2E-3 (negative): Direct bypass and wrong proxy port are blocked.
    [Fact]
    public async Task ProxyRoute_DirectBypassAndWrongPort_AreBlocked()
    {
        Assert.False(await cluster.CanSandboxReachProxyAsync(withDefaultProfileLabel: true, port: 10999));
        Assert.False(await cluster.CanSandboxBypassProxyToEgressEndpointAsync());
    }

    // E2E-4 (negative): When the proxy exit IP does not match the profile expectation, EgressGuard fails closed.
    [Fact]
    public async Task EgressGuard_MismatchedExitIpInCluster_FailsRunWithoutAllowSkip()
    {
        cluster.ResetBackendWithDefaults();
        await cluster.UpsertProxyProfileAsync("default", 10801, expectedExitIp: "198.51.100.77");

        var taskId = await cluster.CreateTaskAsync(
            TaskBuilder.Create()
                .WithTitle("E2E Mismatched Exit IP")
                .WithPrompt("Should fail egress guard")
                .WithRepository(cluster.GitCloneUrl, "main")
                .WithHarness(HarnessType.Mock));

        var run = await cluster.WaitForRunTerminalStateAsync(taskId, expectedRunCount: 1, timeout: TimeSpan.FromMinutes(2));
        Assert.Equal("failed", run.Status);
        Assert.Equal("EXIT_IP_MISMATCH", run.ErrorCode);
    }

    // E2E-5: Full task lifecycle -> Pod 1 completes -> Pod 1 deleted while PVC persists -> follow-up -> Pod 2 reads Pod 1's file.
    [Fact]
    public async Task TaskLifecycle_PersistsPvcAcrossTwoPods_AfterPodCleanup()
    {
        cluster.ResetBackendWithDefaults();
        await cluster.UpsertProxyProfileAsync("default", 10801, expectedExitIp: MinikubeClusterFixture.EgressCheckIp);

        var taskId = await cluster.CreateTaskAsync(
            TaskBuilder.Create()
                .WithTitle("E2E Persistent Workspace")
                .WithPrompt("Run 1: create marker")
                .WithRepository(cluster.GitCloneUrl, "main")
                .WithHarness(HarnessType.Mock)
                .WithOption("mock.targetFile", "e2e-marker.txt"));

        var run1 = await cluster.WaitForRunTerminalStateAsync(taskId, expectedRunCount: 1, timeout: TimeSpan.FromMinutes(2));
        Assert.True(run1.Status == "completed", $"Run 1 ended with '{run1.Status}': [{run1.ErrorCode}] {run1.ErrorMessage}");
        Assert.False(string.IsNullOrWhiteSpace(run1.PvcName));
        Assert.False(string.IsNullOrWhiteSpace(run1.PodName));

        await cluster.WaitForPodDeletedAsync(run1.PodName!, TimeSpan.FromSeconds(60));
        Assert.True(await cluster.PvcExistsAsync(run1.PvcName!));

        await cluster.SendFollowUpMessageAsync(taskId, "Run 2: continue on same workspace");
        var run2 = await cluster.WaitForRunTerminalStateAsync(taskId, expectedRunCount: 2, timeout: TimeSpan.FromMinutes(2));
        Assert.True(run2.Status == "completed", $"Run 2 ended with '{run2.Status}': [{run2.ErrorCode}] {run2.ErrorMessage}");
        Assert.Equal(run1.PvcName, run2.PvcName);
        Assert.NotEqual(run1.PodName, run2.PodName);

        var messagesText = await cluster.GetTaskMessagesTextAsync(taskId);
        Assert.Contains("e2e-marker.txt", messagesText, StringComparison.Ordinal);

        ProxyRouteAssert.AllRequestsCameThroughProxy(cluster.Backend);
    }
}
