using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Security;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class EgressGuardTests
{
    private static readonly Uri ProxyUri = new("http://sing-box.proxy-system.svc:10801");
    private static readonly Uri ControlPlaneUri = new("http://control-plane.platform-control.svc.cluster.local:8080");

    [Fact]
    public async Task VerifyAsync_ExactIpMatch_SucceedsAndReturnsProxyEnvironment()
    {
        var guard = CreateGuard(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("203.0.113.10\n")
        });

        var result = await guard.VerifyAsync(ProxyUri, ControlPlaneUri, CreateStartCommand(expectedIp: "203.0.113.10"));

        Assert.True(result.Succeeded);
        Assert.False(result.Skipped);
        Assert.Equal(IPAddress.Parse("203.0.113.10"), result.ObservedExitIp);
        Assert.Equal("http://sing-box.proxy-system.svc:10801", result.ProxyEnvironment["HTTP_PROXY"]);
        Assert.Contains(".cluster.local", result.ProxyEnvironment["NO_PROXY"]);
    }

    [Fact]
    public async Task VerifyAsync_CidrMatchAndIpv4MappedIpv6_Succeeds()
    {
        var guard = CreateGuard(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("::ffff:203.0.113.42")
        });

        var result = await guard.VerifyAsync(ProxyUri, ControlPlaneUri, CreateStartCommand(expectedCidr: "203.0.113.0/24"));

        Assert.True(result.Succeeded);
        Assert.Equal(IPAddress.Parse("203.0.113.42"), result.ObservedExitIp);
    }

    [Fact]
    public async Task VerifyAsync_IpMismatch_FailsWithExitIpMismatch()
    {
        var guard = CreateGuard(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("198.51.100.77")
        });

        var result = await guard.VerifyAsync(ProxyUri, ControlPlaneUri, CreateStartCommand(expectedIp: "203.0.113.10"));

        Assert.False(result.Succeeded);
        Assert.Equal("EXIT_IP_MISMATCH", result.ErrorCode);
        Assert.Equal(IPAddress.Parse("198.51.100.77"), result.ObservedExitIp);
        Assert.Empty(result.ProxyEnvironment);
    }

    [Fact]
    public async Task VerifyAsync_NoExpectedIpOrCidr_FailsClosedByDefault()
    {
        var guard = CreateGuard(_ => throw new InvalidOperationException("Must not issue HTTP requests when fail-closed"));

        var result = await guard.VerifyAsync(ProxyUri, ControlPlaneUri, CreateStartCommand());

        Assert.False(result.Succeeded);
        Assert.Equal("EXPECTED_EXIT_NOT_CONFIGURED", result.ErrorCode);
    }

    [Fact]
    public async Task VerifyAsync_NoExpectedIpOrCidr_WithExplicitAllowSkip_SucceedsAsSkipped()
    {
        var guard = CreateGuard(_ => throw new InvalidOperationException("Must not issue HTTP requests when skipped"));
        var cmd = CreateStartCommand(options: new Dictionary<string, string>
        {
            [EgressGuardOptions.AllowSkipOptionKey] = "true"
        });

        var result = await guard.VerifyAsync(ProxyUri, ControlPlaneUri, cmd);

        Assert.True(result.Succeeded);
        Assert.True(result.Skipped);
        Assert.Contains(".cluster.local", result.ProxyEnvironment["NO_PROXY"]);
    }

    [Fact]
    public async Task VerifyAsync_PrimaryFails_FallsBackToSecondaryUrl()
    {
        var calls = 0;
        var guard = CreateGuard(req =>
        {
            calls++;
            if (req.RequestUri!.Host == "primary.check.test")
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("203.0.113.10")
            };
        });

        var result = await guard.VerifyAsync(ProxyUri, ControlPlaneUri, CreateStartCommand(expectedIp: "203.0.113.10"));

        Assert.True(result.Succeeded);
        Assert.Equal(2, calls);
        Assert.Equal(IPAddress.Parse("203.0.113.10"), result.ObservedExitIp);
    }

    [Fact]
    public async Task VerifyAsync_Timeout_FailsWithProxyTimeout()
    {
        var guard = new EgressGuard(
            new EgressGuardOptions
            {
                PrimaryCheckUrl = new Uri("http://primary.check.test/ip"),
                FallbackCheckUrl = null,
                Timeout = TimeSpan.FromMilliseconds(80)
            },
            NullLogger<EgressGuard>.Instance,
            _ => new StubHttpMessageHandler(async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

        var result = await guard.VerifyAsync(ProxyUri, ControlPlaneUri, CreateStartCommand(expectedIp: "203.0.113.10"));

        Assert.False(result.Succeeded);
        Assert.Equal("PROXY_TIMEOUT", result.ErrorCode);
    }

    [Fact]
    public async Task VerifyAsync_ProxyUnavailable_FailsWithProxyUnavailable()
    {
        var guard = CreateGuard(_ => throw new HttpRequestException("Connection refused"));

        var result = await guard.VerifyAsync(ProxyUri, ControlPlaneUri, CreateStartCommand(expectedIp: "203.0.113.10"));

        Assert.False(result.Succeeded);
        Assert.Equal("PROXY_UNAVAILABLE", result.ErrorCode);
    }

    private static EgressGuard CreateGuard(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new(
            new EgressGuardOptions
            {
                PrimaryCheckUrl = new Uri("http://primary.check.test/ip"),
                FallbackCheckUrl = new Uri("http://fallback.check.test/ip"),
                Timeout = TimeSpan.FromSeconds(5)
            },
            NullLogger<EgressGuard>.Instance,
            _ => new StubHttpMessageHandler((req, _) => Task.FromResult(responder(req))));

    private static StartTaskCommand CreateStartCommand(
        string? expectedIp = null,
        string? expectedCidr = null,
        IReadOnlyDictionary<string, string>? options = null) =>
        new(
            CommandId: Guid.NewGuid(),
            RunId: Guid.NewGuid(),
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "https://github.com/vl336/agents-platform.git",
            BranchName: "ershov/test",
            Prompt: "test",
            HarnessType: HarnessType.Mock,
            ProxyProfile: "default",
            IssuedAt: DateTimeOffset.UtcNow,
            ExpectedExitIp: expectedIp,
            ExpectedExitCidr: expectedCidr,
            Options: options);

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
