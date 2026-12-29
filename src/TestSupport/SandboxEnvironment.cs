using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Harness;
using Shared.Protocol;

namespace TestSupport;

public sealed record AgyContainerResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    IReadOnlyList<AgyStreamEvent> ParsedEvents);

/// <summary>
/// High-level sandbox environment for PodRunner contract tests.
/// Hides Docker networks, mitmproxy TLS interception, CA certificates, and WireMock.Net
/// behind clean domain methods.
/// </summary>
public sealed class SandboxEnvironment : IAsyncDisposable
{
    public const string DefaultAgyImage = "agents-platform/pod-runner-agy:local";

    private readonly string _internalNetworkName = $"agy-int-{Guid.NewGuid():N}"[..18];
    private readonly string _bridgeNetworkName = $"agy-br-{Guid.NewGuid():N}"[..18];
    private readonly MitmProxyBridge _proxy;
    private bool _started;
    private bool _disposed;

    public AgyBackendStub Backend { get; }

    public string ProxyUrl => _proxy.ProxyUrl;

    public string InternalNetworkName => _internalNetworkName;

    public SandboxEnvironment()
    {
        Backend = new AgyBackendStub();
        _proxy = new MitmProxyBridge(Backend.Port, Backend.ProxyMarker);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started)
        {
            return;
        }

        await ProcessRunner.EnsureSuccessAsync(
            "docker",
            ["network", "create", "--internal", _internalNetworkName],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ProcessRunner.EnsureSuccessAsync(
            "docker",
            ["network", "create", _bridgeNetworkName],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // Dual-homed proxy: internal network sees pod-runner-agy; bridge network reaches host WireMock.Net.
        await _proxy.StartAsync(
            primaryNetwork: _internalNetworkName,
            secondaryNetwork: _bridgeNetworkName,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        _started = true;
    }

    public Task<string> ReadProxyLogsAsync(CancellationToken cancellationToken = default) =>
        _proxy.ReadLogsAsync(cancellationToken);

    /// <summary>
    /// Runs the real agy binary inside pod-runner-agy:local using the exact arguments
    /// produced by <see cref="AgyAgentHarness.BuildArguments"/> and the exact NDJSON format
    /// produced by <see cref="AgyStreamJsonParser.FormatUserTurnNdjson"/>.
    /// </summary>
    public async Task<AgyContainerResult> RunAgyWithCurrentHarnessContractAsync(
        string prompt,
        IReadOnlyDictionary<string, string>? options = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        EnsureStarted();

        var agyArgs = AgyAgentHarness.BuildArguments(options);
        var ndjsonInput = AgyStreamJsonParser.FormatUserTurnNdjson(prompt) + "\n";

        var dockerArgs = BuildBaseDockerArgs(useProxy: true, trustTestCa: true);
        dockerArgs.AddRange(["--entrypoint", "agy", DefaultAgyImage]);
        dockerArgs.AddRange(agyArgs);

        var output = await ProcessRunner.RunAsync(
            "docker",
            dockerArgs,
            stdInText: ndjsonInput,
            timeout: timeout ?? TimeSpan.FromSeconds(25),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var events = ParseEvents(output.StdOut);
        return new AgyContainerResult(output.ExitCode, output.StdOut, output.StdErr, events);
    }

    /// <summary>
    /// Runs <c>agy login</c> with a synthetic authorization code against the stubbed OAuth backend.
    /// </summary>
    public async Task<CommandOutput> RunAgyLoginAsync(
        string authorizationCode = "test-auth-code",
        bool useProxy = true,
        bool trustTestCa = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        EnsureStarted();

        var dockerArgs = BuildBaseDockerArgs(useProxy, trustTestCa);
        dockerArgs.AddRange(["--entrypoint", "agy", DefaultAgyImage, "login"]);

        return await ProcessRunner.RunAsync(
            "docker",
            dockerArgs,
            stdInText: authorizationCode + "\n",
            timeout: timeout ?? TimeSpan.FromSeconds(20),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a shell probe inside the isolated sandbox container (e.g., to verify egress check or TLS behavior).
    /// </summary>
    public async Task<CommandOutput> RunProbeAsync(
        string shellCommand,
        bool useProxy = true,
        bool trustTestCa = true,
        IReadOnlyDictionary<string, string>? extraEnv = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        EnsureStarted();

        var dockerArgs = BuildBaseDockerArgs(useProxy, trustTestCa);
        if (extraEnv is not null)
        {
            foreach (var (key, value) in extraEnv)
            {
                dockerArgs.AddRange(["-e", $"{key}={value}"]);
            }
        }

        dockerArgs.AddRange(["--entrypoint", "bash", DefaultAgyImage, "-c", shellCommand]);

        return await ProcessRunner.RunAsync(
            "docker",
            dockerArgs,
            timeout: timeout ?? TimeSpan.FromSeconds(20),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private List<string> BuildBaseDockerArgs(bool useProxy, bool trustTestCa)
    {
        var args = new List<string>
        {
            "run", "--rm", "-i",
            "--network", _internalNetworkName
        };

        if (trustTestCa)
        {
            args.AddRange([
                "-v", $"{_proxy.CaCertHostPath}:/certs/test-ca.pem:ro",
                "-e", "SSL_CERT_FILE=/certs/test-ca.pem"
            ]);
        }

        if (useProxy)
        {
            args.AddRange([
                "-e", $"HTTP_PROXY={ProxyUrl}",
                "-e", $"HTTPS_PROXY={ProxyUrl}",
                "-e", $"http_proxy={ProxyUrl}",
                "-e", $"https_proxy={ProxyUrl}"
            ]);
        }

        return args;
    }

    private static IReadOnlyList<AgyStreamEvent> ParseEvents(string stdout)
    {
        var events = new List<AgyStreamEvent>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parsed = AgyStreamJsonParser.ParseLine(line);
            if (parsed is not null)
            {
                events.Add(parsed);
            }
        }

        return events;
    }

    private void EnsureStarted()
    {
        if (!_started)
        {
            throw new InvalidOperationException("Call StartAsync before running commands in SandboxEnvironment.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _proxy.DisposeAsync().ConfigureAwait(false);
        await ProcessRunner.RunAsync("docker", ["network", "rm", _internalNetworkName]).ConfigureAwait(false);
        await ProcessRunner.RunAsync("docker", ["network", "rm", _bridgeNetworkName]).ConfigureAwait(false);
        Backend.Dispose();
    }
}
