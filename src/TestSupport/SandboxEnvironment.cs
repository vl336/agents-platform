using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Harness;
using PodRunner.Security;
using Shared.Protocol;

namespace TestSupport;

public sealed record AgyContainerResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    IReadOnlyList<AgyStreamEvent> ParsedEvents);

public sealed record GitSyncRoundTripResult(
    bool Succeeded,
    string ClonedContent,
    string UpdatedContent,
    bool AuthTokenExposedToGit);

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

        try
        {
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
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws.
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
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
    /// Clones a repository through the test proxy, commits a new revision to the remote,
    /// updates the existing <c>.git</c> workspace through the proxy, and checks whether
    /// <c>RUNNER_AUTH_TOKEN</c> leaks into the child environment built for git.
    /// </summary>
    public async Task<GitSyncRoundTripResult> RunGitCloneAndUpdateAsync(
        LocalGitRepository repo,
        string branchName,
        string trackedFileName,
        string updatedContent,
        CancellationToken cancellationToken = default)
    {
        EnsureStarted();

        var hostWsDir = Path.Combine(Path.GetTempPath(), $"git-ws-{Guid.NewGuid():N}");
        Directory.CreateDirectory(hostWsDir);

        try
        {
            var cloneArgs = BuildBaseDockerArgs(useProxy: true, trustTestCa: true);
            cloneArgs.AddRange([
                "-v", $"{hostWsDir}:/tmp/ws",
                "-e", $"{ProtocolConstants.TokenEnvironmentVariable}=super-secret-runner-token",
                "--entrypoint", "bash", DefaultAgyImage,
                "-c",
                $"git -c http.proxy=\"$HTTP_PROXY\" clone --branch {branchName} {repo.CloneUrl} /tmp/ws/repo && " +
                $"cat /tmp/ws/repo/{trackedFileName}"
            ]);

            var cloneOutput = await ProcessRunner.RunAsync("docker", cloneArgs, timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!cloneOutput.Succeeded)
            {
                return new GitSyncRoundTripResult(false, cloneOutput.StdOut + cloneOutput.StdErr, string.Empty, false);
            }

            // Push a second commit to the remote, then fetch/pull into the existing .git workspace.
            await repo.AddCommitAsync(branchName, trackedFileName, updatedContent, "Update tracked file", cancellationToken)
                .ConfigureAwait(false);

            var updateArgs = BuildBaseDockerArgs(useProxy: true, trustTestCa: true);
            updateArgs.AddRange([
                "-v", $"{hostWsDir}:/tmp/ws",
                "-e", $"{ProtocolConstants.TokenEnvironmentVariable}=super-secret-runner-token",
                "--entrypoint", "bash", DefaultAgyImage,
                "-c",
                $"git -C /tmp/ws/repo -c http.proxy=\"$HTTP_PROXY\" pull --ff-only origin {branchName} && " +
                $"cat /tmp/ws/repo/{trackedFileName}"
            ]);

            var updateOutput = await ProcessRunner.RunAsync("docker", updateArgs, timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var childEnv = ChildProcessEnvironment.Build(
                new Dictionary<string, string?>
                {
                    ["HTTP_PROXY"] = ProxyUrl,
                    ["HTTPS_PROXY"] = ProxyUrl,
                    [ProtocolConstants.TokenEnvironmentVariable] = "super-secret-runner-token"
                });

            return new GitSyncRoundTripResult(
                updateOutput.Succeeded,
                cloneOutput.StdOut,
                updateOutput.StdOut,
                childEnv.ContainsKey(ProtocolConstants.TokenEnvironmentVariable));
        }
        finally
        {
            try
            {
                if (Directory.Exists(hostWsDir))
                {
                    Directory.Delete(hostWsDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    /// <summary>
    /// Verifies <see cref="EgressGuard"/> against the stubbed exit-IP endpoint.
    /// </summary>
    public async Task<EgressGuardResult> VerifyEgressGuardAsync(
        string expectedExitIp,
        bool simulateUnreachableProxy = false,
        CancellationToken cancellationToken = default)
    {
        var guardOptions = new EgressGuardOptions
        {
            PrimaryCheckUrl = new Uri("http://egress.test.invalid/egress-ip"),
            FallbackCheckUrl = null,
            Timeout = TimeSpan.FromSeconds(5)
        };

        var guard = new EgressGuard(guardOptions, NullLogger<EgressGuard>.Instance);
        var controlPlaneUrl = new Uri("http://control-plane.local:8080");
        var proxyUri = simulateUnreachableProxy
            ? new Uri("http://127.0.0.1:1")
            : new Uri(Backend.HostReachableUrl);

        var command = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: Guid.NewGuid(),
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "https://example.invalid/repo.git",
            BranchName: "main",
            Prompt: "Verify egress",
            HarnessType: HarnessType.Agy,
            ProxyProfile: "default",
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: expectedExitIp,
            ExpectedExitCidr: null);

        return await guard.VerifyAsync(proxyUri, controlPlaneUrl, command, cancellationToken).ConfigureAwait(false);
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
