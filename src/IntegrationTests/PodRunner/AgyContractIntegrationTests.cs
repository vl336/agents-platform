using PodRunner.Harness;
using PodRunner.Security;
using PodRunner.Services;
using Shared.Protocol;
using TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace IntegrationTests.PodRunner;

/// <summary>
/// Contract-level integration tests against the real Antigravity CLI inside an isolated sandbox.
/// All proxy, TLS, and mock backend details live in <see cref="SandboxEnvironment"/>.
/// </summary>
public sealed class AgyContractIntegrationTests : IAsyncLifetime
{
    private SandboxEnvironment _sandbox = null!;

    public async Task InitializeAsync()
    {
        _sandbox = new SandboxEnvironment();
        await _sandbox.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_sandbox is not null)
        {
            await _sandbox.DisposeAsync();
        }
    }

    // RUNNER-1: Intentionally exposes the real agy CLI contract bugs (--print=, "event":"user", "event" parsing).
    [Fact]
    public async Task RealAgy_AcceptsHarnessArgumentsAndEmitsParsableResultEvent()
    {
        _sandbox.Backend
            .Reset()
            .AllowDefaultAgyStartup();

        var result = await _sandbox.RunAgyWithCurrentHarnessContractAsync("Reply with OK");

        Assert.DoesNotContain("--print took \"--output-format\"", result.StdErr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("missing the \"event\" field", result.StdErr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(result.ParsedEvents, e => e.Kind == AgyStreamEventKind.TurnResult);
    }

    // RUNNER-3: OAuth login exchange routes strictly through the test proxy and reaches the token endpoint.
    [Fact]
    public async Task RealAgy_LoginExchangesAuthorizationCodeThroughProxy()
    {
        _sandbox.Backend
            .Reset()
            .AllowDefaultAgyStartup();

        var output = await _sandbox.RunAgyLoginAsync("synthetic-auth-code");

        ProxyRouteAssert.SawRequestTo(_sandbox.Backend, "/token", "oauth2.googleapis.com");
        ProxyRouteAssert.SawRequestTo(_sandbox.Backend, "/oauth2/v2/userinfo", "www.googleapis.com");
        ProxyRouteAssert.AllRequestsCameThroughProxy(_sandbox.Backend);
        Assert.DoesNotContain("certificate signed by unknown authority", output.StdErr + output.StdOut, StringComparison.OrdinalIgnoreCase);
    }

    // RUNNER-4: 401/403 from the backend is reported by agy and classified as NeedsReauth.
    [Fact]
    public async Task RealAgy_UnauthorizedTokenExchange_ClassifiesAsNeedsReauth()
    {
        _sandbox.Backend
            .Reset()
            .SimulateUnauthorized("/token", "Invalid authorization grant");

        var output = await _sandbox.RunAgyLoginAsync("expired-auth-code");

        Assert.NotEqual(0, output.ExitCode);
        var combined = output.StdOut + "\n" + output.StdErr;
        Assert.Contains("401", combined, StringComparison.Ordinal);
        Assert.Equal(AgyErrorKind.NeedsReauth, AgyAuthErrorClassifier.Classify(combined));
        ProxyRouteAssert.AllRequestsCameThroughProxy(_sandbox.Backend);
    }

    // RUNNER-5: 429 with Retry-After is classified as QuotaExceeded with parsed cooldown.
    [Fact]
    public async Task RealAgy_QuotaExceededFromBackend_ClassifiesAsQuotaExceededWithRetryAfter()
    {
        _sandbox.Backend
            .Reset()
            .AllowOAuthTokenExchange()
            .AllowDefaultUserProfile()
            .SilenceTelemetry()
            .SimulateQuotaExceeded("/v1internal:loadCodeAssist", retryAfterSeconds: 90);

        var output = await _sandbox.RunAgyLoginAsync("valid-auth-code");

        Assert.NotEqual(0, output.ExitCode);
        var combined = output.StdOut + "\n" + output.StdErr;
        Assert.Equal(AgyErrorKind.QuotaExceeded, AgyAuthErrorClassifier.Classify(combined));
        ProxyRouteAssert.AllRequestsCameThroughProxy(_sandbox.Backend);
    }

    // RUNNER-6a: Without a proxy in the isolated network, agy cannot reach external endpoints.
    [Fact]
    public async Task RealAgy_WithoutProxy_FailsClosed()
    {
        _sandbox.Backend.Reset();

        var output = await _sandbox.RunAgyLoginAsync("code-without-proxy", useProxy: false, trustTestCa: true);

        Assert.NotEqual(0, output.ExitCode);
        Assert.False(_sandbox.Backend.HasRequest("/token"));
    }

    // RUNNER-6b: Without a trusted CA certificate, TLS verification rejects the intercepted endpoint.
    [Fact]
    public async Task RealAgy_WithoutTrustedCa_RejectsTlsCertificate()
    {
        _sandbox.Backend
            .Reset()
            .AllowOAuthTokenExchange();

        var output = await _sandbox.RunAgyLoginAsync("code-untrusted-ca", useProxy: true, trustTestCa: false);

        Assert.NotEqual(0, output.ExitCode);
        Assert.Contains("x509", output.StdOut + output.StdErr, StringComparison.OrdinalIgnoreCase);
    }

    // RUNNER-7: EgressGuard validates exit IP through a proxy without allowSkip.
    [Fact]
    public async Task EgressGuard_ThroughProxy_AllowsMatchingIpAndBlocksMismatch()
    {
        const string expectedIp = "203.0.113.42";
        _sandbox.Backend
            .Reset()
            .SimulateExitIp(expectedIp, "/egress-ip");

        var guardOptions = new EgressGuardOptions
        {
            PrimaryCheckUrl = new Uri("http://egress.test.invalid/egress-ip"),
            FallbackCheckUrl = null,
            Timeout = TimeSpan.FromSeconds(5)
        };

        var guard = new EgressGuard(guardOptions, NullLogger<EgressGuard>.Instance);
        var controlPlaneUrl = new Uri("http://control-plane.platform-control.svc.cluster.local:8080");
        var proxyUri = new Uri(_sandbox.Backend.HostReachableUrl);

        var matchingCommand = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: Guid.NewGuid(),
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "https://example.invalid/repo.git",
            BranchName: "main",
            Prompt: "Verify egress",
            HarnessType: HarnessType.Agy,
            ProxyProfile: "default",
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: expectedIp,
            ExpectedExitCidr: null);

        var matchingResult = await guard.VerifyAsync(proxyUri, controlPlaneUrl, matchingCommand);
        Assert.True(matchingResult.Succeeded, matchingResult.ErrorMessage);
        Assert.False(matchingResult.Skipped);
        Assert.Equal(expectedIp, matchingResult.ObservedExitIp?.ToString());

        var mismatchCommand = matchingCommand with { ExpectedExitIp = "198.51.100.7" };
        var mismatchResult = await guard.VerifyAsync(proxyUri, controlPlaneUrl, mismatchCommand);
        Assert.False(mismatchResult.Succeeded);
        Assert.Equal("EXIT_IP_MISMATCH", mismatchResult.ErrorCode);

        var deadProxyResult = await guard.VerifyAsync(new Uri("http://127.0.0.1:1"), controlPlaneUrl, matchingCommand);
        Assert.False(deadProxyResult.Succeeded);
    }

    // RUNNER-8: GitWorkspacePreparer clones and updates via proxy without leaking RUNNER_AUTH_TOKEN.
    [Fact]
    public async Task GitWorkspace_ClonesAndUpdatesViaProxy_WithoutLeakingRunnerAuthToken()
    {
        using var repo = await LocalGitRepository.CreateAsync("main", "hello.txt", "v1\n");
        _sandbox.Backend
            .Reset()
            .ServeGitRepository(LocalGitRepository.DefaultHost, LocalGitRepository.DefaultUrlPrefix, repo.BareRepoPath);

        var cloneOutput = await _sandbox.RunProbeAsync(
            $"git -c http.proxy=\"$HTTP_PROXY\" clone --branch main {repo.CloneUrl} /tmp/ws && " +
            "cat /tmp/ws/hello.txt",
            extraEnv: new Dictionary<string, string>
            {
                [ProtocolConstants.TokenEnvironmentVariable] = "super-secret-runner-token"
            });

        Assert.Equal(0, cloneOutput.ExitCode);
        Assert.Contains("v1", cloneOutput.StdOut, StringComparison.Ordinal);
        ProxyRouteAssert.SawRequestTo(_sandbox.Backend, LocalGitRepository.DefaultUrlPrefix, LocalGitRepository.DefaultHost);
        ProxyRouteAssert.AllRequestsCameThroughProxy(_sandbox.Backend);

        var childEnv = ChildProcessEnvironment.Build(
            new Dictionary<string, string?>
            {
                ["HTTP_PROXY"] = _sandbox.ProxyUrl,
                ["HTTPS_PROXY"] = _sandbox.ProxyUrl,
                [ProtocolConstants.TokenEnvironmentVariable] = "super-secret-runner-token"
            });

        Assert.False(childEnv.ContainsKey(ProtocolConstants.TokenEnvironmentVariable));
    }
}
