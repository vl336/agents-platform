namespace TestSupport;

/// <summary>
/// Manages a mitmproxy Docker container that intercepts HTTPS traffic with a test CA
/// and forwards all requests to the in-process <see cref="AgyBackendStub"/> on the host,
/// never forwarding anything to the real internet.
/// </summary>
public sealed class MitmProxyBridge : IAsyncDisposable
{
    private const string ImageName = "mitmproxy/mitmproxy:latest";
    private readonly string _tempDir;
    private readonly string _containerName;
    private readonly int _targetPort;
    private readonly string _proxyMarker;
    private bool _disposed;

    public string ContainerName => _containerName;

    public int ListenPort => 8080;

    public string ProxyUrl => $"http://{_containerName}:{ListenPort}";

    public string CaCertHostPath { get; }

    public MitmProxyBridge(int targetPort, string proxyMarker, string? containerName = null)
    {
        _targetPort = targetPort;
        _proxyMarker = proxyMarker;
        _containerName = containerName ?? $"test-mitm-{Guid.NewGuid():N}"[..20];
        _tempDir = Path.Combine(Path.GetTempPath(), $"mitm-bridge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        CaCertHostPath = Path.Combine(_tempDir, "mitmproxy-ca-cert.pem");
    }

    public async Task StartAsync(
        string? primaryNetwork = null,
        string? secondaryNetwork = null,
        CancellationToken cancellationToken = default)
    {
        var addonPath = Path.Combine(_tempDir, "router_addon.py");
        var addonScript = $$"""
            from mitmproxy import http

            TARGET_HOST = "host.docker.internal"
            TARGET_PORT = {{_targetPort}}
            PROXY_MARKER = "{{_proxyMarker}}"

            class WireMockRouter:
                def request(self, flow: http.HTTPFlow) -> None:
                    client_ip = flow.client_conn.address[0] if flow.client_conn.address else "unknown"
                    orig_host = flow.request.pretty_host
                    orig_path = flow.request.path
                    print(f"[PROXY_REQ] client={client_ip} {flow.request.method} {orig_host}{orig_path}", flush=True)

                    flow.request.headers["X-Original-Host"] = orig_host
                    flow.request.headers["X-Proxy-Marker"] = PROXY_MARKER
                    flow.request.scheme = "http"
                    flow.request.host = TARGET_HOST
                    flow.request.port = TARGET_PORT

            addons = [WireMockRouter()]
            """;
        await File.WriteAllTextAsync(addonPath, addonScript, cancellationToken).ConfigureAwait(false);

        var runArgs = new List<string>
        {
            "run", "-d",
            "--name", _containerName,
            "--add-host", "host.docker.internal:host-gateway",
            "-v", $"{addonPath}:/addon.py:ro"
        };

        if (!string.IsNullOrWhiteSpace(primaryNetwork))
        {
            runArgs.AddRange(["--network", primaryNetwork]);
        }

        runArgs.AddRange([
            ImageName,
            "mitmdump",
            "-s", "/addon.py",
            "--set", "connection_strategy=lazy",
            "--listen-port", ListenPort.ToString()
        ]);

        await ProcessRunner.EnsureSuccessAsync("docker", runArgs, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(secondaryNetwork))
        {
            await ProcessRunner.EnsureSuccessAsync(
                "docker",
                ["network", "connect", secondaryNetwork, _containerName],
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // Wait for mitmproxy to generate its CA cert and copy it out.
        var ready = false;
        for (var i = 0; i < 30; i++)
        {
            var cp = await ProcessRunner.RunAsync(
                "docker",
                ["cp", $"{_containerName}:/home/mitmproxy/.mitmproxy/mitmproxy-ca-cert.pem", CaCertHostPath],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (cp.Succeeded && File.Exists(CaCertHostPath))
            {
                ready = true;
                break;
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        if (!ready)
        {
            var logs = await ReadLogsAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException($"mitmproxy failed to generate CA certificate.\nLogs:\n{logs}");
        }
    }

    public async Task<string> GetNetworkIpAsync(string networkName, CancellationToken cancellationToken = default)
    {
        var format = "{{(index .NetworkSettings.Networks \"" + networkName + "\").IPAddress}}";
        var output = await ProcessRunner.EnsureSuccessAsync(
            "docker",
            ["inspect", "-f", format, _containerName],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var ip = output.StdOut.Trim();
        if (string.IsNullOrWhiteSpace(ip))
        {
            throw new InvalidOperationException(
                $"Container '{_containerName}' has no IP address on network '{networkName}'.");
        }

        return ip;
    }

    public async Task<string> ReadLogsAsync(CancellationToken cancellationToken = default)
    {
        var result = await ProcessRunner.RunAsync(
            "docker",
            ["logs", _containerName],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return $"{result.StdOut}\n{result.StdErr}";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await ProcessRunner.RunAsync("docker", ["rm", "-f", _containerName]).ConfigureAwait(false);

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
}
