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
        cluster.ResetBackendWithDefaults();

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

    // E2E-3 & E2E-4 (negative): Direct bypass and wrong proxy port are blocked.
    [Fact]
    public async Task ProxyRoute_DirectBypassAndWrongPort_AreBlocked()
    {
        var wrongPort = await cluster.ProbeTcpFromSandboxAsync("sing-box.proxy-system.svc.cluster.local", 10999, proxyProfileLabel: "default");
        Assert.False(wrongPort);

        var directBypass = await cluster.ProbeTcpFromSandboxAsync("egress.test.invalid", 80, proxyProfileLabel: "default");
        Assert.False(directBypass);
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
                .WithHarness(Shared.Protocol.HarnessType.Mock));

        var status = await WaitForRunStatusAsync(taskId, expectedRunCount: 1, timeout: TimeSpan.FromMinutes(2));
        Assert.Equal("failed", status.Status);
    }

    // E2E-5: Full task lifecycle -> Pod 1 completes -> Pod 1 deleted while PVC persists -> follow-up -> Pod 2 reuses same PVC.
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
                .WithHarness(Shared.Protocol.HarnessType.Mock)
                .WithOption("mock.targetFile", "e2e-marker.txt"));

        var run1 = await WaitForRunStatusAsync(taskId, expectedRunCount: 1, timeout: TimeSpan.FromMinutes(2));
        Assert.True(run1.Status == "completed", $"Run 1 ended with '{run1.Status}': [{run1.ErrorCode}] {run1.ErrorMessage}");
        Assert.False(string.IsNullOrWhiteSpace(run1.PvcName));
        Assert.False(string.IsNullOrWhiteSpace(run1.PodName));

        // Verify Pod 1 is deleted while PVC persists.
        await WaitForPodDeletedAsync(run1.PodName!, TimeSpan.FromSeconds(60));
        var pvcCheck = await cluster.KubectlAsync("-n", "agent-sandboxes", "get", "pvc", run1.PvcName!);
        Assert.True(pvcCheck.Succeeded, pvcCheck.StdErr);

        // Send follow-up message -> spawns Pod 2 reusing the exact same PVC.
        await cluster.SendFollowUpMessageAsync(taskId, "Run 2: continue on same workspace");
        var run2 = await WaitForRunStatusAsync(taskId, expectedRunCount: 2, timeout: TimeSpan.FromMinutes(2));
        Assert.True(run2.Status == "completed", $"Run 2 ended with '{run2.Status}': [{run2.ErrorCode}] {run2.ErrorMessage}");
        Assert.Equal(run1.PvcName, run2.PvcName);
        Assert.NotEqual(run1.PodName, run2.PodName);

        ProxyRouteAssert.AllRequestsCameThroughProxy(cluster.Backend);
    }

    private async Task<(string Status, string? PodName, string? PvcName, string? ErrorCode, string? ErrorMessage)> WaitForRunStatusAsync(
        Guid taskId,
        int expectedRunCount,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var details = await cluster.GetTaskDetailsAsync(taskId);
            if (details.RootElement.TryGetProperty("runs", out var runs) &&
                runs.GetArrayLength() >= expectedRunCount)
            {
                var run = runs[expectedRunCount - 1];
                var status = run.GetProperty("status").GetString() ?? string.Empty;
                if (status is "completed" or "failed" or "cancelled" or "timedOut" or "timed_out")
                {
                    var podName = run.TryGetProperty("podName", out var p) ? p.GetString() : null;
                    var pvcName = run.TryGetProperty("pvcName", out var c) ? c.GetString() : null;
                    var errorCode = run.TryGetProperty("errorCode", out var ec) ? ec.GetString() : null;
                    var errorMessage = run.TryGetProperty("errorMessage", out var em) ? em.GetString() : null;
                    return (status, podName, pvcName, errorCode, errorMessage);
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        throw new TimeoutException($"Timed out waiting for run #{expectedRunCount} of task {taskId} to reach a terminal state.");
    }

    private async Task WaitForPodDeletedAsync(string podName, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var res = await cluster.KubectlAsync("-n", "agent-sandboxes", "get", "pod", podName, "--ignore-not-found", "-o", "name");
            if (res.Succeeded && string.IsNullOrWhiteSpace(res.StdOut))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        throw new TimeoutException($"Timed out waiting for pod '{podName}' to be deleted.");
    }
}
