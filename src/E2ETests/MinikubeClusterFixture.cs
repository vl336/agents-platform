using System.Net.Http.Json;
using System.Text.Json;
using TestSupport;

namespace E2ETests;

[CollectionDefinition(Name)]
public sealed class MinikubeClusterCollection : ICollectionFixture<MinikubeClusterFixture>
{
    public const string Name = "MinikubeE2E";
}

/// <summary>
/// Brings up a clean Minikube + Cilium cluster, attaches an external test proxy bridging
/// to an in-process <see cref="AgyBackendStub"/> (WireMock.Net), applies the platform manifests,
/// and unconditionally deletes the cluster and test containers on teardown.
/// </summary>
public sealed class MinikubeClusterFixture : IAsyncLifetime
{
    public const string ProfileName = "agents-platform-e2e";
    public const string EgressCheckIp = "203.0.113.100";

    private readonly string _bridgeNetwork = $"e2e-br-{Guid.NewGuid():N}"[..16];
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"e2e-overlay-{Guid.NewGuid():N}");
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
        Directory.CreateDirectory(_tempDir);

        // 1. Start in-process WireMock.Net backend first.
        Backend = new AgyBackendStub()
            .AllowDefaultAgyStartup()
            .SimulateExitIp(EgressCheckIp, "/egress-ip");

        _gitRepo = await LocalGitRepository.CreateAsync("main", "marker.txt", "initial-content\n")
            .ConfigureAwait(false);
        Backend.ServeGitRepository(LocalGitRepository.DefaultHost, LocalGitRepository.DefaultUrlPrefix, _gitRepo.BareRepoPath);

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

        // 5. Apply base manifests + CA ConfigMap + E2E sing-box config pointing to external test proxy.
        await ApplyE2EManifestsAsync().ConfigureAwait(false);

        // 6. Wait for core workloads to become Ready.
        await EnsureClusterReadyAsync().ConfigureAwait(false);

        // 7. Open local port-forward to ControlPlane Operator API (8081).
        StartOperatorPortForward();
    }

    public async Task<CommandOutput> KubectlAsync(params string[] args)
    {
        var fullArgs = new List<string> { "--context", ProfileName };
        fullArgs.AddRange(args);
        return await ProcessRunner.RunAsync("kubectl", fullArgs, timeout: TimeSpan.FromSeconds(90))
            .ConfigureAwait(false);
    }

    public async Task<string> ReadProxyLogsAsync()
    {
        if (_proxy is null)
        {
            return string.Empty;
        }

        return await _proxy.ReadLogsAsync().ConfigureAwait(false);
    }

    public async Task<bool> ProbeTcpFromSandboxAsync(string host, int port, string? proxyProfileLabel = null)
    {
        var podName = $"probe-{Guid.NewGuid():N}"[..16];
        var overrides = string.IsNullOrWhiteSpace(proxyProfileLabel)
            ? "{\"apiVersion\":\"v1\",\"spec\":{\"restartPolicy\":\"Never\"}}"
            : "{\"apiVersion\":\"v1\",\"metadata\":{\"labels\":{\"proxy-profile\":\"" + proxyProfileLabel + "\"}},\"spec\":{\"restartPolicy\":\"Never\"}}";

        var cmd = $"python3 -c \"import socket; s=socket.create_connection(('{host}', {port}), timeout=4); s.close()\" 2>/dev/null " +
                  $"|| (exec 3<>/dev/tcp/{host}/{port}) 2>/dev/null";

        var result = await KubectlAsync(
            "-n", "agent-sandboxes",
            "run", podName,
            "--rm", "-i",
            "--restart=Never",
            "--image=busybox:1.36",
            "--overrides", overrides,
            "--", "sh", "-c", $"nc -zw4 {host} {port}").ConfigureAwait(false);

        _ = cmd;
        return result.Succeeded;
    }

    public async Task<bool> ProbeDnsFromSandboxAsync(string hostname)
    {
        var podName = $"dns-{Guid.NewGuid():N}"[..14];
        var result = await KubectlAsync(
            "-n", "agent-sandboxes",
            "run", podName,
            "--rm", "-i",
            "--restart=Never",
            "--image=busybox:1.36",
            "--", "nslookup", "-timeout=3", hostname).ConfigureAwait(false);

        return result.Succeeded;
    }

    public async Task UpsertProxyProfileAsync(
        string name,
        int proxyPort,
        string? expectedExitIp,
        CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient { BaseAddress = OperatorApiBaseUri };
        var response = await http.PutAsJsonAsync(
            $"/api/proxy-profiles/{name}",
            new
            {
                proxyPort,
                expectedExitIp,
                isEnabled = true,
                description = "E2E test profile"
            },
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task SendFollowUpMessageAsync(
        Guid taskId,
        string content,
        CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient { BaseAddress = OperatorApiBaseUri };
        var response = await http.PostAsJsonAsync(
            $"/api/tasks/{taskId}/messages",
            new { content },
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task<JsonDocument> GetTaskDetailsAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient { BaseAddress = OperatorApiBaseUri };
        var json = await http.GetStringAsync($"/api/tasks/{taskId}", cancellationToken).ConfigureAwait(false);
        return JsonDocument.Parse(json);
    }

    public void ResetBackendWithDefaults()
    {
        Backend
            .Reset()
            .AllowDefaultAgyStartup()
            .SimulateExitIp(EgressCheckIp, "/egress-ip");

        if (_gitRepo is not null)
        {
            Backend.ServeGitRepository(
                LocalGitRepository.DefaultHost,
                LocalGitRepository.DefaultUrlPrefix,
                _gitRepo.BareRepoPath);
        }
    }

    public async Task<Guid> CreateTaskAsync(TaskBuilder builder, CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient { BaseAddress = OperatorApiBaseUri };
        var response = await http.PostAsJsonAsync("/api/tasks", builder.BuildApiPayload(), cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    public async Task DisposeAsync()
    {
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

        if (_proxy is not null)
        {
            await _proxy.DisposeAsync().ConfigureAwait(false);
        }

        _gitRepo?.Dispose();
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

    private async Task ApplyE2EManifestsAsync()
    {
        var minikubeOverlay = Path.Combine(RepoRoot, "infra", "clusters", "minikube");
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            ["--context", ProfileName, "apply", "-k", minikubeOverlay],
            timeout: TimeSpan.FromMinutes(2)).ConfigureAwait(false);

        // Create ConfigMap containing the test proxy CA cert for sandbox pods.
        if (_proxy is not null)
        {
            var cmYaml = await ProcessRunner.EnsureSuccessAsync(
                "kubectl",
                [
                    "--context", ProfileName,
                    "-n", "agent-sandboxes",
                    "create", "configmap", "e2e-custom-ca",
                    $"--from-file=ca.crt={_proxy.CaCertHostPath}",
                    "--dry-run=client", "-o", "yaml"
                ]).ConfigureAwait(false);

            await ProcessRunner.EnsureSuccessAsync(
                "kubectl",
                ["--context", ProfileName, "apply", "-f", "-"],
                stdInText: cmYaml.StdOut).ConfigureAwait(false);
        }

        // Create bootstrap secret required by postgres and control-plane.
        var cpSecretYaml = await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            [
                "--context", ProfileName,
                "-n", "platform-control",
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
                    server_port = _proxy?.ListenPort ?? 8080
                }
            }
        });

        var singBoxPath = Path.Combine(_tempDir, "sing-box.json");
        await File.WriteAllTextAsync(singBoxPath, singBoxConfig).ConfigureAwait(false);

        var sbSecret = await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            [
                "--context", ProfileName,
                "-n", "proxy-system",
                "create", "secret", "generic", "sing-box-config",
                $"--from-file=config.json={singBoxPath}",
                "--dry-run=client", "-o", "yaml"
            ]).ConfigureAwait(false);

        await ProcessRunner.EnsureSuccessAsync(
            "kubectl",
            ["--context", ProfileName, "apply", "-f", "-"],
            stdInText: sbSecret.StdOut).ConfigureAwait(false);

        await KubectlAsync("-n", "proxy-system", "rollout", "restart", "deployment/sing-box").ConfigureAwait(false);

        // Configure ControlPlane to mount the test CA ConfigMap and check egress via WireMock.Net.
        await KubectlAsync(
            "-n", "platform-control",
            "set", "env", "deployment/control-plane",
            "Sandbox__CustomCaConfigMapName=e2e-custom-ca",
            "Sandbox__EgressCheckUrl=https://egress.test.invalid/egress-ip",
            "Sandbox__EgressCheckFallbackUrl=none",
            "Sandbox__EgressCheckTimeoutSeconds=10").ConfigureAwait(false);
    }

    private async Task EnsureClusterReadyAsync()
    {
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "wait", "--for=condition=Ready", "nodes", "--all", "--timeout=90s"]);
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "-n", "proxy-system", "rollout", "status", "deployment/sing-box", "--timeout=120s"]);
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "-n", "platform-control", "rollout", "status", "statefulset/postgres", "--timeout=120s"]);
        await ProcessRunner.EnsureSuccessAsync(
            "kubectl", ["--context", ProfileName, "-n", "platform-control", "rollout", "status", "deployment/control-plane", "--timeout=120s"]);
    }

    private void StartOperatorPortForward()
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "kubectl",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--context");
        psi.ArgumentList.Add(ProfileName);
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("platform-control");
        psi.ArgumentList.Add("port-forward");
        psi.ArgumentList.Add("svc/control-plane");
        psi.ArgumentList.Add($"{OperatorApiBaseUri.Port}:8081");

        _portForward = System.Diagnostics.Process.Start(psi);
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
