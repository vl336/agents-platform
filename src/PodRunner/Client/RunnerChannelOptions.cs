using Microsoft.AspNetCore.Http.Connections.Client;
using Shared.Protocol;

namespace PodRunner.Client;

public sealed class RunnerChannelOptions
{
    public required Uri ControlPlaneUrl { get; init; }

    public required Guid RunId { get; init; }

    public required string PodName { get; init; }

    public required string AuthToken { get; init; }

    public string RunnerVersion { get; init; } = "0.1.0";

    public string ProtocolVersion { get; init; } = ProtocolConstants.ProtocolVersion;

    public TimeSpan HeartbeatInterval { get; init; } =
        TimeSpan.FromSeconds(ProtocolConstants.HeartbeatIntervalSeconds);

    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } =
        ProtocolConstants.ReconnectDelaysSeconds
            .Select(static s => TimeSpan.FromSeconds(s))
            .ToArray();

    public int MaxPendingEvents { get; init; } = 512;

    public Action<HttpConnectionOptions>? ConfigureHttpConnection { get; init; }

    public Uri BuildHubUri()
    {
        var baseUri = ControlPlaneUrl.ToString().TrimEnd('/');
        var hubPath = ProtocolConstants.RunnerHubPath.StartsWith('/')
            ? ProtocolConstants.RunnerHubPath
            : "/" + ProtocolConstants.RunnerHubPath;
        return new Uri(baseUri + hubPath, UriKind.Absolute);
    }

    public void Validate()
    {
        if (ControlPlaneUrl is null || !ControlPlaneUrl.IsAbsoluteUri)
        {
            throw new ArgumentException("ControlPlaneUrl must be an absolute URI.", nameof(ControlPlaneUrl));
        }

        if (RunId == Guid.Empty)
        {
            throw new ArgumentException("RunId must not be empty.", nameof(RunId));
        }

        if (string.IsNullOrWhiteSpace(PodName))
        {
            throw new ArgumentException("PodName must not be empty.", nameof(PodName));
        }

        if (string.IsNullOrWhiteSpace(AuthToken))
        {
            throw new ArgumentException("AuthToken must not be empty.", nameof(AuthToken));
        }

        if (HeartbeatInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(HeartbeatInterval), "HeartbeatInterval must be positive.");
        }

        if (MaxPendingEvents < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxPendingEvents), "MaxPendingEvents must be at least 1.");
        }

        if (ReconnectDelays is null || ReconnectDelays.Count == 0)
        {
            throw new ArgumentException("ReconnectDelays must contain at least one delay.", nameof(ReconnectDelays));
        }
    }
}
