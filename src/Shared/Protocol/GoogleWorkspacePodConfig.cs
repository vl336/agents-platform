namespace Shared.Protocol;

/// <summary>
/// Ephemeral per-run Google Workspace configuration passed from ControlPlane to PodRunner
/// via per-run Kubernetes Secret (<see cref="ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable"/>).
/// Contains only a short-lived OAuth access token — never ClientSecret or RefreshToken.
/// </summary>
public sealed record GoogleWorkspacePodConfig(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    string DocsApiBaseUrl,
    string DriveApiBaseUrl,
    string? McpServerCommand = null,
    IReadOnlyList<string>? McpServerArgs = null)
{
    public override string ToString() =>
        $"GoogleWorkspacePodConfig {{ AccessToken = [REDACTED], ExpiresAt = {ExpiresAt:O}, DocsApiBaseUrl = {DocsApiBaseUrl}, DriveApiBaseUrl = {DriveApiBaseUrl}, McpServerCommand = {McpServerCommand} }}";
}
