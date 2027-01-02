using PodRunner.Client;
using PodRunner.Security;
using Shared.Protocol;

namespace PodRunner.Hosting;

public sealed record PodRunnerRuntimeOptions(
    Uri ControlPlaneUrl,
    Uri? ProxyUri,
    string? WorkspaceDirectory);

public sealed record PodRunnerConfiguration(
    RunnerChannelOptions Channel,
    EgressGuardOptions EgressGuard,
    PodRunnerRuntimeOptions Runtime)
{
    public static bool TryFromEnvironment(
        Func<string, string?> getEnv,
        out PodRunnerConfiguration? configuration,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(getEnv);

        configuration = null;
        errorMessage = null;

        var controlPlaneUrlRaw = getEnv("CONTROL_PLANE_URL");
        var runIdRaw = getEnv("RUNNER_RUN_ID");
        var authToken = getEnv(ProtocolConstants.TokenEnvironmentVariable);
        var podName = getEnv("POD_NAME")
            ?? getEnv("HOSTNAME")
            ?? Environment.MachineName;

        var proxyUrlRaw = getEnv("PROXY_URL");
        if (string.IsNullOrWhiteSpace(proxyUrlRaw))
        {
            proxyUrlRaw = getEnv("HTTP_PROXY");
        }

        Uri? proxyUri = null;
        if (!string.IsNullOrWhiteSpace(proxyUrlRaw))
        {
            if (!Uri.TryCreate(proxyUrlRaw, UriKind.Absolute, out var parsedProxyUri))
            {
                errorMessage = $"Invalid PROXY_URL / HTTP_PROXY value: '{proxyUrlRaw}'.";
                return false;
            }

            proxyUri = parsedProxyUri;
        }

        var egressPrimaryRaw = getEnv("EGRESS_CHECK_URL");
        var egressFallbackRaw = getEnv("EGRESS_CHECK_FALLBACK_URL");
        var egressTimeoutRaw = getEnv("EGRESS_CHECK_TIMEOUT_SECONDS");

        var primaryCheckUrl = new Uri("https://api.ipify.org");
        if (!string.IsNullOrWhiteSpace(egressPrimaryRaw))
        {
            if (!Uri.TryCreate(egressPrimaryRaw, UriKind.Absolute, out var parsedPrimary))
            {
                errorMessage = $"Invalid EGRESS_CHECK_URL value: '{egressPrimaryRaw}'.";
                return false;
            }

            primaryCheckUrl = parsedPrimary;
        }

        Uri? fallbackCheckUrl = new("https://ifconfig.me/ip");
        if (!string.IsNullOrWhiteSpace(egressFallbackRaw))
        {
            if (string.Equals(egressFallbackRaw.Trim(), "none", StringComparison.OrdinalIgnoreCase))
            {
                fallbackCheckUrl = null;
            }
            else if (Uri.TryCreate(egressFallbackRaw, UriKind.Absolute, out var parsedFallback))
            {
                fallbackCheckUrl = parsedFallback;
            }
            else
            {
                errorMessage = $"Invalid EGRESS_CHECK_FALLBACK_URL value: '{egressFallbackRaw}'.";
                return false;
            }
        }

        var checkTimeout = TimeSpan.FromSeconds(ProtocolConstants.ProxyCheckTimeoutSeconds);
        if (!string.IsNullOrWhiteSpace(egressTimeoutRaw))
        {
            if (!int.TryParse(egressTimeoutRaw, out var timeoutSec) || timeoutSec <= 0)
            {
                errorMessage = $"Invalid EGRESS_CHECK_TIMEOUT_SECONDS value: '{egressTimeoutRaw}'.";
                return false;
            }

            checkTimeout = TimeSpan.FromSeconds(timeoutSec);
        }

        if (string.IsNullOrWhiteSpace(controlPlaneUrlRaw) ||
            !Uri.TryCreate(controlPlaneUrlRaw, UriKind.Absolute, out var controlPlaneUrl) ||
            !Guid.TryParse(runIdRaw, out var runId) ||
            string.IsNullOrWhiteSpace(authToken))
        {
            errorMessage =
                $"Missing required environment variables: CONTROL_PLANE_URL, RUNNER_RUN_ID, {ProtocolConstants.TokenEnvironmentVariable}.";
            return false;
        }

        var egressOptions = new EgressGuardOptions
        {
            PrimaryCheckUrl = primaryCheckUrl,
            FallbackCheckUrl = fallbackCheckUrl,
            Timeout = checkTimeout
        };
        egressOptions.Validate();

        var channelOptions = new RunnerChannelOptions
        {
            ControlPlaneUrl = controlPlaneUrl,
            RunId = runId,
            PodName = podName,
            AuthToken = authToken
        };
        channelOptions.Validate();

        var workspaceDir = getEnv("WORKSPACE_DIR");
        var runtimeOptions = new PodRunnerRuntimeOptions(controlPlaneUrl, proxyUri, workspaceDir);

        configuration = new PodRunnerConfiguration(channelOptions, egressOptions, runtimeOptions);
        return true;
    }
}
