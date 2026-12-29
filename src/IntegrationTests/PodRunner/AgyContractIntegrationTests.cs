using PodRunner.Harness;
using TestSupport;

namespace IntegrationTests.PodRunner;

/// <summary>
/// Contract-level integration tests against the real Antigravity CLI inside an isolated sandbox.
/// All proxy, TLS, Docker, and mock backend details live in <see cref="SandboxEnvironment"/>.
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

        var now = DateTimeOffset.UtcNow;
        var retryAfter = AgyAuthErrorClassifier.TryParseRetryAfter(combined, now);
        Assert.NotNull(retryAfter);
        Assert.True(retryAfter > now);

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

        var matchingResult = await _sandbox.VerifyEgressGuardAsync(expectedIp);
        Assert.True(matchingResult.Succeeded, matchingResult.ErrorMessage);
        Assert.False(matchingResult.Skipped);
        Assert.Equal(expectedIp, matchingResult.ObservedExitIp?.ToString());

        var mismatchResult = await _sandbox.VerifyEgressGuardAsync("198.51.100.7");
        Assert.False(mismatchResult.Succeeded);
        Assert.Equal("EXIT_IP_MISMATCH", mismatchResult.ErrorCode);

        var deadProxyResult = await _sandbox.VerifyEgressGuardAsync(expectedIp, simulateUnreachableProxy: true);
        Assert.False(deadProxyResult.Succeeded);
    }

    // RUNNER-8: Git clones and updates an existing workspace through the proxy without exposing the runner auth token.
    [Fact]
    public async Task GitWorkspace_ClonesAndUpdatesViaProxy_WithoutLeakingRunnerAuthToken()
    {
        using var repo = await LocalGitRepository.CreateAsync("main", "hello.txt", "v1\n");
        _sandbox.Backend
            .Reset()
            .ServeGitRepository(LocalGitRepository.DefaultHost, LocalGitRepository.DefaultUrlPrefix, repo.BareRepoPath);

        var syncResult = await _sandbox.RunGitCloneAndUpdateAsync(repo, "main", "hello.txt", "v2\n");

        Assert.True(syncResult.Succeeded, syncResult.ClonedContent);
        Assert.Contains("v1", syncResult.ClonedContent, StringComparison.Ordinal);
        Assert.Contains("v2", syncResult.UpdatedContent, StringComparison.Ordinal);
        Assert.False(syncResult.AuthTokenExposedToGit);
        ProxyRouteAssert.SawRequestTo(_sandbox.Backend, LocalGitRepository.DefaultUrlPrefix, LocalGitRepository.DefaultHost);
        ProxyRouteAssert.AllRequestsCameThroughProxy(_sandbox.Backend);
    }
}
