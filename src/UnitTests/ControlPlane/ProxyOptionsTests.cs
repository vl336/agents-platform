using ControlPlane.Orchestration;
using Microsoft.Extensions.Configuration;

namespace UnitTests.ControlPlane;

public sealed class ProxyOptionsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"proxy-opts-{Guid.NewGuid():N}");

    [Fact]
    public void Validator_AcceptsValidDefaultsAndIpOrCidr()
    {
        var validator = new ProxyOptionsValidator();

        Assert.True(validator.Validate(null, new ProxyOptions()).Succeeded);
        Assert.True(validator.Validate(null, new ProxyOptions
        {
            Host = "sing-box.proxy-system.svc.cluster.local",
            Port = 10801,
            ExpectedExitIp = "203.0.113.10",
            ExpectedExitCidr = "203.0.113.0/24"
        }).Succeeded);
        Assert.True(validator.Validate(null, new ProxyOptions
        {
            Host = "127.0.0.1",
            Port = 65535,
            ExpectedExitIp = "2001:db8::1",
            ExpectedExitCidr = "2001:db8::/32"
        }).Succeeded);
        Assert.True(validator.Validate(null, new ProxyOptions
        {
            Host = "::1",
            Port = 10801
        }).Succeeded);
        Assert.Equal("http://[::1]:10801", ProxyOptions.FormatProxyUrl("::1", 10801));
    }

    [Theory]
    [InlineData("", 10801, null, null)]
    [InlineData("http://sing-box", 10801, null, null)]
    [InlineData("sing-box:10801", 10801, null, null)]
    [InlineData("user:pass@sing-box", 10801, null, null)]
    [InlineData("sing-box/path", 10801, null, null)]
    [InlineData("sing box", 10801, null, null)]
    [InlineData("sing-box", 0, null, null)]
    [InlineData("sing-box", 65536, null, null)]
    [InlineData("sing-box", 10801, "999.999.999.999", null)]
    [InlineData("sing-box", 10801, null, "198.51.100.0/99")]
    public void Validator_RejectsInvalidValues(
        string host,
        int port,
        string? expectedExitIp,
        string? expectedExitCidr)
    {
        var validator = new ProxyOptionsValidator();
        var result = validator.Validate(null, new ProxyOptions
        {
            Host = host,
            Port = port,
            ExpectedExitIp = expectedExitIp,
            ExpectedExitCidr = expectedExitCidr
        });

        Assert.True(result.Failed);
    }

    [Fact]
    public void AddProxyConfigurationFile_LoadsJsonAndPreservesEnvironmentPrecedence()
    {
        Directory.CreateDirectory(_tempDir);
        var filePath = Path.Combine(_tempDir, "proxy.config.json");
        File.WriteAllText(filePath, """
            {
              "Proxy": {
                "Host": "proxy.from.file",
                "Port": 10888,
                "ExpectedExitIp": "203.0.113.42",
                "ExpectedExitCidr": "203.0.113.0/24"
              }
            }
            """);

        var envKey = "Proxy__ExpectedExitIp";
        var previousEnv = Environment.GetEnvironmentVariable(envKey);
        try
        {
            Environment.SetEnvironmentVariable(envKey, "198.51.100.77");

            var builder = new ConfigurationBuilder();
            builder.AddEnvironmentVariables("DOTNET_");
            builder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Proxy:Host"] = "proxy.from.appsettings",
                ["Proxy:Port"] = "10801",
                ["Proxy:ExpectedExitIp"] = "203.0.113.1"
            });
            builder.AddEnvironmentVariables();
            builder.AddProxyConfigurationFile(filePath);

            var config = builder.Build();
            var options = config.GetSection(ProxyOptions.SectionName).Get<ProxyOptions>();

            Assert.NotNull(options);
            Assert.Equal("proxy.from.file", options.Host);
            Assert.Equal(10888, options.Port);
            Assert.Equal("198.51.100.77", options.ExpectedExitIp);
            Assert.Equal("203.0.113.0/24", options.ExpectedExitCidr);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, previousEnv);
        }
    }

    [Fact]
    public void AddProxyConfigurationFile_SupportsRelativePathWithParentTraversal()
    {
        var nestedDir = Path.Combine(_tempDir, "nested");
        Directory.CreateDirectory(nestedDir);
        var filePath = Path.Combine(_tempDir, "proxy.config.json");
        File.WriteAllText(filePath, """{ "Proxy": { "Host": "relative.proxy", "Port": 10809 } }""");

        var relativePath = Path.GetRelativePath(Directory.GetCurrentDirectory(), filePath);
        var builder = new ConfigurationBuilder();
        builder.AddProxyConfigurationFile(relativePath);

        var config = builder.Build();
        var options = config.GetSection(ProxyOptions.SectionName).Get<ProxyOptions>();

        Assert.NotNull(options);
        Assert.Equal("relative.proxy", options.Host);
        Assert.Equal(10809, options.Port);
    }

    [Fact]
    public void AddProxyConfigurationFile_ExplicitMissingFile_ThrowsOnBuild()
    {
        var missingPath = Path.Combine(_tempDir, "does-not-exist.json");
        var builder = new ConfigurationBuilder();
        builder.AddProxyConfigurationFile(missingPath);

        Assert.ThrowsAny<Exception>(() => builder.Build());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
