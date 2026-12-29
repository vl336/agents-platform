using TestSupport;

namespace E2ETests;

/// <summary>
/// Full-cluster E2E contract tests on a clean Minikube + Cilium cluster.
/// All cluster orchestration, proxy bridging, and stubbing live in <see cref="MinikubeClusterFixture"/>.
/// </summary>
[Collection(MinikubeClusterCollection.Name)]
[Trait("Category", "E2E")]
public sealed class ClusterE2ETests(MinikubeClusterFixture cluster)
{
    // E2E-1: Cluster nodes, core services, and network policies are active.
    [Fact]
    public async Task Cluster_StartsWithCoreServicesAndNetworkPolicies()
    {
        var nodes = await cluster.KubectlAsync("get", "nodes", "-o", "name");
        var policies = await cluster.KubectlAsync("-n", "agent-sandboxes", "get", "cnp", "-o", "name");

        Assert.True(nodes.Succeeded, nodes.StdErr);
        Assert.True(policies.Succeeded, policies.StdErr);
        Assert.Contains("agent-sandboxes-base", policies.StdOut, StringComparison.Ordinal);
        Assert.Contains("agent-sandboxes-proxy-default", policies.StdOut, StringComparison.Ordinal);
    }

    // E2E-2: CiliumNetworkPolicy matrix blocks direct egress, external DNS, Postgres, and Operator API (8081).
    [Fact]
    public async Task NetworkPolicy_EnforcesDefaultDenyAndProxyProfileIsolation()
    {
        Assert.False(await cluster.ProbeTcpFromSandboxAsync("1.1.1.1", 443));
        Assert.False(await cluster.ProbeDnsFromSandboxAsync("example.com"));
        Assert.True(await cluster.ProbeDnsFromSandboxAsync("control-plane.platform-control.svc.cluster.local"));

        Assert.True(await cluster.ProbeTcpFromSandboxAsync("control-plane.platform-control.svc.cluster.local", 8080));
        Assert.False(await cluster.ProbeTcpFromSandboxAsync("control-plane.platform-control.svc.cluster.local", 8081));
        Assert.False(await cluster.ProbeTcpFromSandboxAsync("postgres.platform-control.svc.cluster.local", 5432));

        Assert.True(await cluster.ProbeTcpFromSandboxAsync("sing-box.proxy-system.svc.cluster.local", 10801, proxyProfileLabel: "default"));
        Assert.False(await cluster.ProbeTcpFromSandboxAsync("sing-box.proxy-system.svc.cluster.local", 10801, proxyProfileLabel: null));
    }

    // E2E-3 & E2E-4: Traffic from sandbox egress check routes through sing-box -> external test proxy -> backend.
    [Fact]
    public async Task SandboxTraffic_RoutesStrictlyThroughConfiguredExternalProxy()
    {
        cluster.Backend
            .Reset()
            .AllowDefaultAgyStartup()
            .SimulateExitIp(MinikubeClusterFixture.EgressCheckIp, "/egress-ip");

        var probe = await cluster.KubectlAsync(
            "-n", "agent-sandboxes",
            "run", $"egress-{Guid.NewGuid():N}"[..16],
            "--rm", "-i",
            "--restart=Never",
            "--image=curlimages/curl:8.11.1",
            "--overrides",
            """{"apiVersion":"v1","metadata":{"labels":{"proxy-profile":"default"}},"spec":{"restartPolicy":"Never"}}""",
            "--", "curl", "-fsS", "-x", "http://sing-box.proxy-system.svc.cluster.local:10801",
            "http://egress.test.invalid/egress-ip");

        Assert.True(probe.Succeeded, probe.StdErr);
        Assert.Contains(MinikubeClusterFixture.EgressCheckIp, probe.StdOut, StringComparison.Ordinal);

        ProxyRouteAssert.SawRequestTo(cluster.Backend, "/egress-ip", "egress.test.invalid");
        ProxyRouteAssert.AllRequestsCameThroughProxy(cluster.Backend);
    }

    // E2E-5: Task creation API accepts a task built with TaskBuilder against the external git repo.
    [Fact]
    public async Task TaskLifecycle_CreatesTaskWithPersistentWorkspaceContract()
    {
        var taskId = await cluster.CreateTaskAsync(
            TaskBuilder.Create()
                .WithTitle("E2E Persistent Workspace")
                .WithPrompt("Verify workspace persistence")
                .WithRepository(cluster.GitCloneUrl, "main")
                .WithHarness(Shared.Protocol.HarnessType.Mock));

        Assert.NotEqual(Guid.Empty, taskId);
    }
}
