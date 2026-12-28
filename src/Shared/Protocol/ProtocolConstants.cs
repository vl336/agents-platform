using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shared.Protocol;

public static class ProtocolConstants
{
    public const string ProtocolVersion = "1.0";
    public const string RunnerHubPath = "/hubs/runner";
    public const string TokenEnvironmentVariable = "RUNNER_AUTH_TOKEN";
    public const string SessionBundleEnvironmentVariable = "HARNESS_SESSION_BUNDLE";
    public const string GitHubTokenEnvironmentVariable = "GH_TOKEN";
    public const string GoogleWorkspaceConfigEnvironmentVariable = "GOOGLE_WORKSPACE_CONFIG";
    public const string GoogleWorkspaceAccessTokenEnvironmentVariable = "GOOGLE_WORKSPACE_ACCESS_TOKEN";
    public const string AuthorizationScheme = "Bearer";

    public const int DefaultTokenTtlSeconds = 900;
    public const int TokenRotationThresholdSeconds = 300;
    public const int PreviousTokenGraceSeconds = 60;
    public const int TerminalRetryGraceSeconds = 60;

    public const int HeartbeatIntervalSeconds = 15;
    public const int ServerKeepAliveIntervalSeconds = 15;
    public const int ServerClientTimeoutSeconds = 45;
    public const int PodStartupTimeoutSeconds = 120;
    public const int ProxyCheckTimeoutSeconds = 30;
    public const int ZombieTimeoutSeconds = 90;
    public const int CancelGracePeriodSeconds = 30;

    public const int MaxMessageSizeBytes = 256 * 1024;
    public const int MaxLogChunkBytes = 16 * 1024;
    public const int MaxSessionBundleBytes = 192 * 1024;

    public static readonly IReadOnlyList<int> ReconnectDelaysSeconds =
        Array.AsReadOnly([0, 2, 5, 10, 15, 30]);
}

public static class ProtocolErrorCodes
{
    public const string NeedsReauth = "NEEDS_REAUTH";
    public const string QuotaExceeded = "QUOTA_EXCEEDED";
}

public static class ProtocolJson
{
    public static void Configure(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.PropertyNameCaseInsensitive = true;
        if (!options.Converters.OfType<JsonStringEnumConverter>().Any())
        {
            options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        }
    }
}
