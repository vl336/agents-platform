using System.Net;
using Shared.Protocol;

namespace PodRunner.Security;

public sealed class EgressGuardOptions
{
    public const string AllowSkipOptionKey = "egressGuard.allowSkip";

    public Uri PrimaryCheckUrl { get; init; } = new("https://api.ipify.org");

    public Uri? FallbackCheckUrl { get; init; } = new("https://ifconfig.me/ip");

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(ProtocolConstants.ProxyCheckTimeoutSeconds);

    public void Validate()
    {
        if (PrimaryCheckUrl is null || !PrimaryCheckUrl.IsAbsoluteUri)
        {
            throw new ArgumentException("PrimaryCheckUrl must be an absolute URI.", nameof(PrimaryCheckUrl));
        }

        if (FallbackCheckUrl is not null && !FallbackCheckUrl.IsAbsoluteUri)
        {
            throw new ArgumentException("FallbackCheckUrl must be an absolute URI when specified.", nameof(FallbackCheckUrl));
        }

        if (Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Timeout must be positive.");
        }
    }
}

public sealed record EgressGuardResult(
    bool Succeeded,
    bool Skipped,
    IPAddress? ObservedExitIp,
    IReadOnlyDictionary<string, string> ProxyEnvironment,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public interface IEgressGuard
{
    Task<EgressGuardResult> VerifyAsync(
        Uri? proxyUri,
        Uri controlPlaneUrl,
        StartTaskCommand command,
        CancellationToken cancellationToken = default);
}
