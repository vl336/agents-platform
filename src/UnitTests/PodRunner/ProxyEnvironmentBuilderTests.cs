using System.Diagnostics;
using PodRunner.Security;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class ProxyEnvironmentBuilderTests
{
    [Fact]
    public void Build_SetsAllProxyVariablesAndMandatoryNoProxyEntries()
    {
        var proxyUri = new Uri("http://sing-box.proxy-system.svc.cluster.local:10801");
        var controlPlaneUri = new Uri("http://control-plane.platform-control.svc.cluster.local:8080");

        var env = ProxyEnvironmentBuilder.Build(proxyUri, controlPlaneUri, ["10.96.0.1"]);

        Assert.Equal("http://sing-box.proxy-system.svc.cluster.local:10801", env["HTTP_PROXY"]);
        Assert.Equal("http://sing-box.proxy-system.svc.cluster.local:10801", env["HTTPS_PROXY"]);
        Assert.Equal("http://sing-box.proxy-system.svc.cluster.local:10801", env["ALL_PROXY"]);
        Assert.Equal(env["HTTP_PROXY"], env["http_proxy"]);
        Assert.Equal(env["HTTPS_PROXY"], env["https_proxy"]);
        Assert.Equal(env["ALL_PROXY"], env["all_proxy"]);
        Assert.Equal(env["NO_PROXY"], env["no_proxy"]);

        var noProxyParts = env["NO_PROXY"].Split(',');
        Assert.Contains("localhost", noProxyParts);
        Assert.Contains("127.0.0.1", noProxyParts);
        Assert.Contains("::1", noProxyParts);
        Assert.Contains(".cluster.local", noProxyParts);
        Assert.Contains(".svc", noProxyParts);
        Assert.Contains("control-plane.platform-control.svc.cluster.local", noProxyParts);
        Assert.Contains("10.96.0.1", noProxyParts);
    }

    [Theory]
    [InlineData("ftp://proxy.local:21")]
    [InlineData("file:///tmp/proxy")]
    public void Build_UnsupportedProxyScheme_ThrowsArgumentException(string rawUri)
    {
        Assert.Throws<ArgumentException>(() =>
            ProxyEnvironmentBuilder.Build(new Uri(rawUri), new Uri("http://control-plane:8080")));
    }

    [Fact]
    public void Build_Ipv6AndSocks5hProxyUris_FormattedCorrectly()
    {
        var cpUri = new Uri("http://control-plane.platform-control.svc.cluster.local:8080");

        var ipv6Env = ProxyEnvironmentBuilder.Build(new Uri("http://[::1]:10801"), cpUri);
        Assert.Equal("http://[::1]:10801", ipv6Env["HTTP_PROXY"]);

        var socksEnv = ProxyEnvironmentBuilder.Build(new Uri("socks5h://user:pass@proxy.local:1080"), cpUri);
        Assert.Equal("socks5h://user:pass@proxy.local:1080", socksEnv["ALL_PROXY"]);
    }

    [Fact]
    public async Task ChildProcess_ReceivesProxyEnvAndNeverReceivesRunnerToken()
    {
        var sentinel = "secret-runner-token-" + Guid.NewGuid().ToString("N");
        var previous = Environment.GetEnvironmentVariable(ProtocolConstants.TokenEnvironmentVariable);

        try
        {
            Environment.SetEnvironmentVariable(ProtocolConstants.TokenEnvironmentVariable, sentinel);

            var proxyEnv = ProxyEnvironmentBuilder.Build(
                new Uri("http://sing-box.proxy-system.svc:10801"),
                new Uri("http://control-plane.platform-control.svc.cluster.local:8080"));

            var startInfo = OperatingSystem.IsWindows()
                ? ChildProcessEnvironment.CreateStartInfo("cmd.exe", ["/c", "set"], extraVariables: proxyEnv)
                : ChildProcessEnvironment.CreateStartInfo("/usr/bin/env", extraVariables: proxyEnv);

            using var process = Process.Start(startInfo);
            Assert.NotNull(process);

            var stdout = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.Equal(0, process.ExitCode);
            Assert.Contains("HTTP_PROXY=http://sing-box.proxy-system.svc:10801", stdout, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("HTTPS_PROXY=http://sing-box.proxy-system.svc:10801", stdout, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(".cluster.local", stdout, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("control-plane.platform-control.svc.cluster.local", stdout, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(sentinel, stdout, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ProtocolConstants.TokenEnvironmentVariable, previous);
        }
    }
}
