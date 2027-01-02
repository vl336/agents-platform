using PodRunner.Hosting;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class PodRunnerConfigurationTests
{
    private static Dictionary<string, string?> ValidEnv() => new()
    {
        ["CONTROL_PLANE_URL"] = "http://control-plane:8080",
        ["RUNNER_RUN_ID"] = Guid.NewGuid().ToString(),
        [ProtocolConstants.TokenEnvironmentVariable] = "test-token"
    };

    [Fact]
    public void TryFromEnvironment_WithMinimalValidEnv_UsesDefaults()
    {
        var env = ValidEnv();

        var ok = PodRunnerConfiguration.TryFromEnvironment(
            key => env.GetValueOrDefault(key),
            out var config,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(config);
        Assert.Equal(new Uri("http://control-plane:8080"), config.Channel.ControlPlaneUrl);
        Assert.Equal(Guid.Parse(env["RUNNER_RUN_ID"]!), config.Channel.RunId);
        Assert.Equal("test-token", config.Channel.AuthToken);
        Assert.Equal(Environment.MachineName, config.Channel.PodName);
        Assert.Null(config.Runtime.ProxyUri);
        Assert.Equal(new Uri("https://api.ipify.org"), config.EgressGuard.PrimaryCheckUrl);
        Assert.Equal(new Uri("https://ifconfig.me/ip"), config.EgressGuard.FallbackCheckUrl);
        Assert.Equal(TimeSpan.FromSeconds(ProtocolConstants.ProxyCheckTimeoutSeconds), config.EgressGuard.Timeout);
    }

    [Fact]
    public void TryFromEnvironment_WhenProxyUrlMissing_FallsBackToHttpProxy()
    {
        var env = ValidEnv();
        env["PROXY_URL"] = "  ";
        env["HTTP_PROXY"] = "http://proxy:3128";

        var ok = PodRunnerConfiguration.TryFromEnvironment(
            key => env.GetValueOrDefault(key),
            out var config,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal(new Uri("http://proxy:3128"), config!.Runtime.ProxyUri);
    }

    [Fact]
    public void TryFromEnvironment_WhenFallbackIsNone_DisablesFallback()
    {
        var env = ValidEnv();
        env["EGRESS_CHECK_FALLBACK_URL"] = " none ";

        var ok = PodRunnerConfiguration.TryFromEnvironment(
            key => env.GetValueOrDefault(key),
            out var config,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Null(config!.EgressGuard.FallbackCheckUrl);
    }

    [Fact]
    public void TryFromEnvironment_PodNameFallbackOrder_PodNameThenHostname()
    {
        var env = ValidEnv();
        env["HOSTNAME"] = "host-01";
        env["POD_NAME"] = "pod-01";

        Assert.True(PodRunnerConfiguration.TryFromEnvironment(key => env.GetValueOrDefault(key), out var config1, out _));
        Assert.Equal("pod-01", config1!.Channel.PodName);

        env.Remove("POD_NAME");
        Assert.True(PodRunnerConfiguration.TryFromEnvironment(key => env.GetValueOrDefault(key), out var config2, out _));
        Assert.Equal("host-01", config2!.Channel.PodName);
    }

    [Theory]
    [InlineData("PROXY_URL", "not-a-uri")]
    [InlineData("EGRESS_CHECK_URL", "relative/path")]
    [InlineData("EGRESS_CHECK_FALLBACK_URL", "not-a-url")]
    [InlineData("EGRESS_CHECK_TIMEOUT_SECONDS", "0")]
    [InlineData("EGRESS_CHECK_TIMEOUT_SECONDS", "-5")]
    [InlineData("EGRESS_CHECK_TIMEOUT_SECONDS", "abc")]
    public void TryFromEnvironment_WithInvalidOptionalValue_ReturnsFalse(string key, string value)
    {
        var env = ValidEnv();
        env[key] = value;

        var ok = PodRunnerConfiguration.TryFromEnvironment(
            k => env.GetValueOrDefault(k),
            out var config,
            out var error);

        Assert.False(ok);
        Assert.Null(config);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("CONTROL_PLANE_URL")]
    [InlineData("RUNNER_RUN_ID")]
    [InlineData(ProtocolConstants.TokenEnvironmentVariable)]
    public void TryFromEnvironment_WithMissingRequiredValue_ReturnsFalse(string missingKey)
    {
        var env = ValidEnv();
        env.Remove(missingKey);

        var ok = PodRunnerConfiguration.TryFromEnvironment(
            k => env.GetValueOrDefault(k),
            out var config,
            out var error);

        Assert.False(ok);
        Assert.Null(config);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
