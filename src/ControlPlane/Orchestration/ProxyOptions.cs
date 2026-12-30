using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Options;

namespace ControlPlane.Orchestration;

public sealed class ProxyOptions
{
    public const string SectionName = "Proxy";
    public const string ConfigPathEnvironmentVariable = "PROXY_CONFIG_PATH";
    public const string DefaultConfigFileName = "proxy.config.json";
    public const string DefaultHost = "sing-box.proxy-system.svc.cluster.local";
    public const int DefaultPort = 10801;

    public string Host { get; set; } = DefaultHost;

    public int Port { get; set; } = DefaultPort;

    public string? ExpectedExitIp { get; set; }

    public string? ExpectedExitCidr { get; set; }
}

public static class ProxyConfigurationExtensions
{
    /// <summary>
    /// Adds the single proxy JSON configuration file before environment variable sources
    /// so that environment variables (<c>Proxy__*</c>) and test overrides keep higher precedence.
    /// When <c>PROXY_CONFIG_PATH</c> (or <paramref name="explicitPath"/>) is specified, the file is required (fail-fast).
    /// </summary>
    public static IConfigurationBuilder AddProxyConfigurationFile(
        this IConfigurationBuilder configuration,
        string? explicitPath = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var configuredPath = explicitPath ?? Environment.GetEnvironmentVariable(ProxyOptions.ConfigPathEnvironmentVariable);
        var hasExplicitPath = !string.IsNullOrWhiteSpace(configuredPath);
        var path = hasExplicitPath
            ? configuredPath!.Trim()
            : ProxyOptions.DefaultConfigFileName;

        var source = new JsonConfigurationSource
        {
            Path = path,
            Optional = !hasExplicitPath,
            ReloadOnChange = false
        };
        source.ResolveFileProvider();

        var envSourceIndex = -1;
        for (var i = 0; i < configuration.Sources.Count; i++)
        {
            if (configuration.Sources[i] is EnvironmentVariablesConfigurationSource)
            {
                envSourceIndex = i;
                break;
            }
        }

        if (envSourceIndex >= 0)
        {
            configuration.Sources.Insert(envSourceIndex, source);
        }
        else
        {
            configuration.Sources.Add(source);
        }

        return configuration;
    }
}

public sealed class ProxyOptionsValidator : IValidateOptions<ProxyOptions>
{
    public ValidateOptionsResult Validate(string? name, ProxyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(options.Host) ||
            options.Host.Contains("://", StringComparison.Ordinal) ||
            options.Host.Any(char.IsWhiteSpace))
        {
            errors.Add("Proxy:Host must be a non-empty hostname or IP address without scheme or whitespace.");
        }

        if (options.Port is < 1 or > 65535)
        {
            errors.Add($"Proxy:Port must be between 1 and 65535 (got {options.Port}).");
        }

        if (!string.IsNullOrWhiteSpace(options.ExpectedExitIp) &&
            !IPAddress.TryParse(options.ExpectedExitIp.Trim(), out _))
        {
            errors.Add($"Proxy:ExpectedExitIp '{options.ExpectedExitIp}' is not a valid IP address.");
        }

        if (!string.IsNullOrWhiteSpace(options.ExpectedExitCidr) &&
            !IPNetwork.TryParse(options.ExpectedExitCidr.Trim(), out _))
        {
            errors.Add($"Proxy:ExpectedExitCidr '{options.ExpectedExitCidr}' is not a valid CIDR network.");
        }

        return errors.Count > 0
            ? ValidateOptionsResult.Fail(errors)
            : ValidateOptionsResult.Success;
    }
}
