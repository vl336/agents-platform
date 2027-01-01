using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using TestSupport;

namespace E2ETests;

[CollectionDefinition(Name)]
public sealed class MinikubeClusterCollection : ICollectionFixture<MinikubeClusterFixture>
{
    public const string Name = "MinikubeE2E";
}

public sealed record TaskRunOutcome(
    string Status,
    string? SandboxId,
    string? VolumeId,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// Brings up a clean Minikube + Cilium cluster, attaches an external test proxy bridging
/// to an in-process <see cref="AgyBackendStub"/> (WireMock.Net), applies the platform manifests,
/// exposes readable contract-level operations to tests, and unconditionally deletes the cluster on teardown.
/// </summary>
public sealed class MinikubeClusterFixture : IAsyncLifetime
{
    public const string ProfileName = "agents-platform-e2e";
    public const string EgressCheckIp = "203.0.113.100";

    private const string SandboxNamespace = "agent-sandboxes";
    private const string ControlPlaneNamespace = "platform-control";
    private const string ProxyNamespace = "proxy-system";
    private const string ControlPlaneService = "control-plane.platform-control.svc.cluster.local";
    private const string PostgresService = "postgres.platform-control.svc.cluster.local";
    private const string SingBoxService = "sing-box.proxy-system.svc.cluster.local";

    private readonly string _bridgeNetwork = $"e2e-br-{Guid.NewGuid():N}"[..16];
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"e2e-overlay-{Guid.NewGuid():N}");
    private HttpClient? _apiClient;
    private MitmProxyBridge? _proxy;
    private LocalGitRepository? _gitRepo;
    private System.Diagnostics.Process? _portForward;

    public AgyBackendStub Backend { get; private set; } = null!;

    public string ProxyIpInClusterNetwork { get; private set; } = string.Empty;

    public string GitCloneUrl => _gitRepo?.CloneUrl ?? throw new InvalidOperationException("Git repository not initialized.");

    public Uri OperatorApiBaseUri { get; } = new("http://127.0.0.1:28081");

    public string RepoRoot { get; } = FindRepoRoot();

    public async Task InitializeAsync()
    {
        try
        {
            Directory.CreateDirectory(_tempDir);

            // 1. Start in-process WireMock.Net backend first.
            Backend = new AgyBackendStub()
                .AllowDefaultAgyStartup()
                .SimulateExitIp(EgressCheckIp, "/egress-ip");

            _gitRepo = await LocalGitRepository.CreateAsync("main", "marker.txt", "initial-content\n")
                .ConfigureAwait(false);
            ResetBackendWithDefaults();

            // 2. Start a clean Minikube + Cilium cluster.
            await ProcessRunner.EnsureSuccessAsync(
                "minikube",
                ["start", "-p", ProfileName, "--driver=docker", "--cni=cilium", "--wait=all"],
                timeout: TimeSpan.FromMinutes(6)).ConfigureAwait(false);

            // 3. Create external bridge network and start mitmproxy connected to both Minikube and host WireMock.Net.
            await ProcessRunner.EnsureSuccessAsync("docker", ["network", "create", _bridgeNetwork])
                .ConfigureAwait(false);

            _proxy = new MitmProxyBridge(Backend.Port, Backend.ProxyMarker, containerName: $"e2e-mitm-{Guid.NewGuid():N}"[..18]);
            await _proxy.StartAsync(primaryNetwork: ProfileName, secondaryNetwork: _bridgeNetwork)
                .ConfigureAwait(false);

            ProxyIpInClusterNetwork = await _proxy.GetNetworkIpAsync(ProfileName).ConfigureAwait(false);

            // 4. Load locally built platform images into Minikube.
            await ProcessRunner.EnsureSuccessAsync(
                "minikube",
                ["image", "load", "-p", ProfileName, "agents-platform/control-plane:local"],
                timeout: TimeSpan.FromMinutes(3)).ConfigureAwait(false);
            await ProcessRunner.EnsureSuccessAsync(
                "minikube",
                ["image", "load", "-p", ProfileName, "agents-platform/pod-runner-base:local"],
                timeout: TimeSpan.FromMinutes(3)).ConfigureAwait(false);
            await ProcessRunner.EnsureSuccessAsync(
                "minikube",
                ["image", "load", "-p", ProfileName, "agents-platform/pod-runner-agy:local"],
                timeout: TimeSpan.FromMinutes(3)).ConfigureAwait(false);

            // 5. Apply base manifests + CA ConfigMap + bootstrap secrets + sing-box config.
            await ApplyE2EManifestsAsync().ConfigureAwait(false);

            // 6. Wait for core workloads to become Ready.
            await EnsureClusterReadyAsync().ConfigureAwait(false);

            // 7. Open local port-forward to ControlPlane Operator API (8081) and wait until accepting TCP.
            await StartOperatorPortForwardAsync().ConfigureAwait(false);
            _apiClient = new HttpClient { BaseAddress = OperatorApiBaseUri };
        }
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws.
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public void ResetBackendWithDefaults(string? exitIp = null)
    {
        Backend
            .Reset()
            .AllowDefaultAgyStartup()
            .SimulateExitIp(exitIp ?? EgressCheckIp, "/egress-ip");

        if (_gitRepo is not null)
        {
            Backend.ServeGitRepository(
                LocalGitRepository.DefaultHost,
                LocalGitRepository.DefaultUrlPrefix,
                _gitRepo.BareRepoPath);
        }
    }

    public async Task<string> GetNodesAsync()
    {
        var output = await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "get", "nodes", "-o", "name"]).ConfigureAwait(false);
        return output.StdOut;
    }

    public async Task<string> GetActiveNetworkPoliciesAsync()
    {
        var output = await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "-n", SandboxNamespace, "get", "cnp", "-o", "name"]).ConfigureAwait(false);
        return output.StdOut;
    }

    public Task<bool> CanSandboxReachExternalInternetAsync() =>
        ProbeTcpFromSandboxAsync("1.1.1.1", 443);

    public Task<bool> CanSandboxResolveExternalDnsAsync() =>
        ProbeDnsFromSandboxAsync("example.com");

    public Task<bool> CanSandboxResolveClusterDnsAsync() =>
        ProbeDnsFromSandboxAsync(ControlPlaneService);

    public Task<bool> CanSandboxReachRunnerApiAsync() =>
        ProbeTcpFromSandboxAsync(ControlPlaneService, 8080);

    public Task<bool> CanSandboxReachOperatorApiAsync() =>
        ProbeTcpFromSandboxAsync(ControlPlaneService, 8081);

    public Task<bool> CanSandboxReachPostgresAsync() =>
        ProbeTcpFromSandboxAsync(PostgresService, 5432);

    public Task<bool> CanSandboxReachProxyAsync(int port = 10801) =>
        ProbeTcpFromSandboxAsync(SingBoxService, port);

    public Task<bool> CanSandboxBypassProxyToEgressEndpointAsync() =>
        ProbeTcpFromSandboxAsync("egress.test.invalid", 80);

    public async Task<CommandOutput> ProbeEgressCheckThroughProxyAsync(bool useHttps = true)
    {
        var podName = $"egress-{Guid.NewGuid():N}"[..16];

        var overrides = useHttps
            ? """{"apiVersion":"v1","spec":{"restartPolicy":"Never","containers":[{"name":"probe","image":"curlimages/curl:8.11.1","command":["curl","-fsS","--cacert","/etc/ssl/custom/ca.crt","-x","http://sing-box.proxy-system.svc.cluster.local:10801","https://egress.test.invalid/egress-ip"],"volumeMounts":[{"name":"custom-ca","mountPath":"/etc/ssl/custom","readOnly":true}]}],"volumes":[{"name":"custom-ca","configMap":{"name":"e2e-custom-ca"}}]}}"""
            : """{"apiVersion":"v1","spec":{"restartPolicy":"Never","containers":[{"name":"probe","image":"curlimages/curl:8.11.1","command":["curl","-fsS","-x","http://sing-box.proxy-system.svc.cluster.local:10801","http://egress.test.invalid/egress-ip"]}]}}""";

        return await KubectlAsync(
            "-n", SandboxNamespace,
            "run", podName,
            "--rm", "-i",
            "--restart=Never",
            "--image=curlimages/curl:8.11.1",
            "--overrides", overrides).ConfigureAwait(false);
    }

    public async Task<string> ReadProxyLogsAsync()
    {
        if (_proxy is null)
        {
            return string.Empty;
        }

        return await _proxy.ReadLogsAsync().ConfigureAwait(false);
    }

    public async Task<Guid> CreateTaskAsync(TaskBuilder builder, CancellationToken cancellationToken = default)
    {
        var response = await GetApiClient().PostAsJsonAsync("/api/tasks", builder.BuildApiPayload(), cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    public async Task SendFollowUpMessageAsync(
        Guid taskId,
        string content,
        CancellationToken cancellationToken = default)
    {
        var response = await GetApiClient().PostAsJsonAsync(
            $"/api/tasks/{taskId}/messages",
            new { content },
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task<TaskRunOutcome> WaitForRunTerminalStateAsync(
        Guid taskId,
        int expectedRunCount,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var details = await GetTaskDetailsAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (details.RootElement.TryGetProperty("runs", out var runs) &&
                runs.GetArrayLength() >= expectedRunCount)
            {
                var run = runs[expectedRunCount - 1];
                var status = run.GetProperty("status").GetString() ?? string.Empty;
                if (status is "completed" or "failed" or "cancelled" or "timedOut" or "timed_out")
                {
                    return new TaskRunOutcome(
                        status,
                        run.TryGetProperty("sandboxId", out var p) ? p.GetString() : null,
                        run.TryGetProperty("volumeId", out var c) ? c.GetString() : null,
                        run.TryGetProperty("errorCode", out var ec) ? ec.GetString() : null,
                        run.TryGetProperty("errorMessage", out var em) ? em.GetString() : null);
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out waiting for run #{expectedRunCount} of task {taskId} to reach a terminal state.");
    }

    public async Task<string> GetTaskMessagesTextAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        using var details = await GetTaskDetailsAsync(taskId, cancellationToken).ConfigureAwait(false);
        if (!details.RootElement.TryGetProperty("messages", out var messages))
        {
            return string.Empty;
        }

        return string.Join(
            Environment.NewLine,
            messages.EnumerateArray()
                .Select(m => m.TryGetProperty("content", out var c) ? c.GetString() ?? string.Empty : string.Empty));
    }

    public async Task WaitForPodDeletedAsync(string podName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var res = await KubectlAsync("-n", SandboxNamespace, "get", "pod", podName, "--ignore-not-found", "-o", "name")
                .ConfigureAwait(false);
            if (res.Succeeded && string.IsNullOrWhiteSpace(res.StdOut))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out waiting for pod '{podName}' to be deleted.");
    }

    public async Task<bool> PvcExistsAsync(string pvcName)
    {
        var res = await KubectlAsync("-n", SandboxNamespace, "get", "pvc", pvcName).ConfigureAwait(false);
        return res.Succeeded;
    }

    public async Task DisposeAsync()
    {
        _apiClient?.Dispose();
        _apiClient = null;

        try
        {
            if (_portForward is { HasExited: false })
            {
                _portForward.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }

        _portForward?.Dispose();
        _portForward = null;

        if (_proxy is not null)
        {
            await _proxy.DisposeAsync().ConfigureAwait(false);
            _proxy = null;
        }

        _gitRepo?.Dispose();
        _gitRepo = null;

        Backend?.Dispose();

        await ProcessRunner.RunAsync("minikube", ["delete", "-p", ProfileName]).ConfigureAwait(false);
        await ProcessRunner.RunAsync("docker", ["network", "rm", _bridgeNetwork]).ConfigureAwait(false);

        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private HttpClient GetApiClient() =>
        _apiClient ?? throw new InvalidOperationException("MinikubeClusterFixture API client is not initialized.");

    private async Task<JsonDocument> GetTaskDetailsAsync(Guid taskId, CancellationToken cancellationToken)
    {
        var json = await GetApiClient().GetStringAsync($"/api/tasks/{taskId}", cancellationToken).ConfigureAwait(false);
        return JsonDocument.Parse(json);
    }

    private async Task<CommandOutput> KubectlAsync(params string[] args)
    {
        var fullArgs = new List<string> { "--context", ProfileName };
        fullArgs.AddRange(args);
        return await ProcessRunner.RunAsync("kubectl", fullArgs, timeout: TimeSpan.FromSeconds(90))
            .ConfigureAwait(false);
    }

    private async Task<bool> ProbeTcpFromSandboxAsync(string host, int port)
    {
        var podName = $"probe-{Guid.NewGuid():N}"[..16];
        const string overrides = """{"apiVersion":"v1","spec":{"restartPolicy":"Never"}}""";

        var result = await KubectlAsync(
            "-n", SandboxNamespace,
            "run", podName,
            "--rm", "-i",
            "--restart=Never",
            "--image=busybox:1.36",
            "--overrides", overrides,
            "--", "sh", "-c", $"nc -zw4 {host} {port}").ConfigureAwait(false);

        return result.Succeeded;
    }

    private async Task<bool> ProbeDnsFromSandboxAsync(string hostname)
    {
        var podName = $"dns-{Guid.NewGuid():N}"[..14];
        var result = await KubectlAsync(
            "-n", SandboxNamespace,
            "run", podName,
            "--rm", "-i",
            "--restart=Never",
            "--image=busybox:1.36",
            "--", "nslookup", "-timeout=3", hostname).ConfigureAwait(false);

        return result.Succeeded;
    }

    private async Task ApplyE2EManifestsAsync()
    {
        var minikubeOverlay = Path.Combine(RepoRoot, "infra", "clusters", "minikube");
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            ["--context", ProfileName, "apply", "-k", minikubeOverlay],
            timeout: TimeSpan.FromMinutes(2)).ConfigureAwait(false);

        var proxy = _proxy ?? throw new InvalidOperationException("MitmProxyBridge must be started before applying manifests.");

        // Create ConfigMap containing the test proxy CA cert for sandbox pods.
        var cmYaml = await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            [
                "--context", ProfileName,
                "-n", SandboxNamespace,
                "create", "configmap", "e2e-custom-ca",
                $"--from-file=ca.crt={proxy.CaCertHostPath}",
                "--dry-run=client", "-o", "yaml"
            ]).ConfigureAwait(false);

        await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            ["--context", ProfileName, "apply", "-f", "-"],
            stdInText: cmYaml.StdOut).ConfigureAwait(false);

        // Create bootstrap secret required by postgres and control-plane.
        var cpSecretYaml = await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            [
                "--context", ProfileName,
                "-n", ControlPlaneNamespace,
                "create", "secret", "generic", "platform-control-secrets",
                "--from-literal=POSTGRES_USER=agents",
                "--from-literal=POSTGRES_PASSWORD=e2e-postgres-password",
                "--from-literal=POSTGRES_DB=agents_platform",
                "--from-literal=RUNNER_TOKEN_SIGNING_KEY=e2e-signing-key-at-least-32-bytes-long!!",
                "--dry-run=client", "-o", "yaml"
            ]).ConfigureAwait(false);

        await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            ["--context", ProfileName, "apply", "-f", "-"],
            stdInText: cpSecretYaml.StdOut).ConfigureAwait(false);

        // Create ControlPlane single-proxy config Secret (mounted at /etc/control-plane/proxy/proxy.json).
        var proxyConfigJson = JsonSerializer.Serialize(new
        {
            Proxy = new
            {
                Host = SingBoxService,
                Port = 10801,
                ExpectedExitIp = EgressCheckIp,
                ExpectedExitCidr = (string?)null
            }
        });

        var proxyConfigPath = Path.Combine(_tempDir, "proxy.json");
        await File.WriteAllTextAsync(proxyConfigPath, proxyConfigJson).ConfigureAwait(false);

        var proxyConfigSecret = await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            [
                "--context", ProfileName,
                "-n", ControlPlaneNamespace,
                "create", "secret", "generic", "control-plane-proxy-config",
                $"--from-file=proxy.json={proxyConfigPath}",
                "--dry-run=client", "-o", "yaml"
            ]).ConfigureAwait(false);

        await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            ["--context", ProfileName, "apply", "-f", "-"],
            stdInText: proxyConfigSecret.StdOut).ConfigureAwait(false);

        // Create sing-box Secret pointing outbound strictly to the external test proxy IP.
        var singBoxConfig = JsonSerializer.Serialize(new
        {
            log = new { level = "info" },
            inbounds = new[]
            {
                new { type = "http", tag = "default-in", listen = "0.0.0.0", listen_port = 10801 }
            },
            outbounds = new[]
            {
                new
                {
                    type = "http",
                    tag = "e2e-external-proxy",
                    server = ProxyIpInClusterNetwork,
                    server_port = proxy.ListenPort
                }
            }
        });

        var singBoxPath = Path.Combine(_tempDir, "sing-box.json");
        await File.WriteAllTextAsync(singBoxPath, singBoxConfig).ConfigureAwait(false);

        var sbSecret = await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            [
                "--context", ProfileName,
                "-n", ProxyNamespace,
                "create", "secret", "generic", "sing-box-config",
                $"--from-file=config.json={singBoxPath}",
                "--dry-run=client", "-o", "yaml"
            ]).ConfigureAwait(false);

        await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            ["--context", ProfileName, "apply", "-f", "-"],
            stdInText: sbSecret.StdOut).ConfigureAwait(false);

        await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            ["--context", ProfileName, "-n", ProxyNamespace, "rollout", "restart", "deployment/sing-box"]).ConfigureAwait(false);

        // Configure ControlPlane to mount the test CA ConfigMap and check egress via WireMock.Net.
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            [
                "--context", ProfileName,
                "-n", ControlPlaneNamespace,
                "set", "env", "deployment/control-plane",
                "Sandbox__CustomCaConfigMapName=e2e-custom-ca",
                "Sandbox__EgressCheckUrl=https://egress.test.invalid/egress-ip",
                "Sandbox__EgressCheckFallbackUrl=none",
                "Sandbox__EgressCheckTimeoutSeconds=10"
            ]).ConfigureAwait(false);
    }

    private async Task EnsureClusterReadyAsync()
    {
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "wait", "--for=condition=Ready", "nodes", "--all", "--timeout=90s"]);
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "-n", ProxyNamespace, "rollout", "status", "deployment/sing-box", "--timeout=120s"]);
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "-n", ControlPlaneNamespace, "rollout", "status", "statefulset/postgres", "--timeout=120s"]);
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "-n", ControlPlaneNamespace, "rollout", "status", "deployment/control-plane", "--timeout=120s"]);
    }

    private async Task StartOperatorPortForwardAsync()
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "kubectl",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("--context");
        psi.ArgumentList.Add(ProfileName);
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add(ControlPlaneNamespace);
        psi.ArgumentList.Add("port-forward");
        psi.ArgumentList.Add("svc/control-plane");
        psi.ArgumentList.Add($"{OperatorApiBaseUri.Port}:8081");

        _portForward = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start kubectl port-forward.");

        // Wait up to 15 seconds until the forwarded port accepts TCP connections.
        for (var i = 0; i < 30; i++)
        {
            if (_portForward.HasExited)
            {
                var err = await _portForward.StandardError.ReadToEndAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"kubectl port-forward exited prematurely ({_portForward.ExitCode}): {err}");
            }

            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync("127.0.0.1", OperatorApiBaseUri.Port).ConfigureAwait(false);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(500).ConfigureAwait(false);
            }
        }

        throw new TimeoutException($"Timed out waiting for Operator API port-forward on 127.0.0.1:{OperatorApiBaseUri.Port}.");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AgentsPlatform.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate AgentsPlatform.sln from test base directory.");
    }
}
