namespace ControlPlane.Integrations.GoogleWorkspace;

public sealed class GoogleWorkspaceOptions
{
    public const string SectionName = "Integrations:GoogleWorkspace";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? RefreshToken { get; set; }

    public string TokenEndpoint { get; set; } = "https://oauth2.googleapis.com/token";
    public string DocsApiBaseUrl { get; set; } = "https://docs.googleapis.com";
    public string DriveApiBaseUrl { get; set; } = "https://www.googleapis.com/drive/v3";

    public List<string> Scopes { get; set; } =
    [
        "https://www.googleapis.com/auth/documents",
        "https://www.googleapis.com/auth/drive.file"
    ];

    public string? McpServerCommand { get; set; }
    public List<string> McpServerArgs { get; set; } = [];

    public string? ResolveClientId() =>
        !string.IsNullOrWhiteSpace(ClientId)
            ? ClientId.Trim()
            : Environment.GetEnvironmentVariable("GOOGLE_WORKSPACE_CLIENT_ID")?.Trim();

    public string? ResolveClientSecret() =>
        !string.IsNullOrWhiteSpace(ClientSecret)
            ? ClientSecret.Trim()
            : Environment.GetEnvironmentVariable("GOOGLE_WORKSPACE_CLIENT_SECRET")?.Trim();

    public string? ResolveRefreshToken() =>
        !string.IsNullOrWhiteSpace(RefreshToken)
            ? RefreshToken.Trim()
            : Environment.GetEnvironmentVariable("GOOGLE_WORKSPACE_REFRESH_TOKEN")?.Trim();

    public bool IsConfigured() =>
        !string.IsNullOrWhiteSpace(ResolveClientId()) &&
        !string.IsNullOrWhiteSpace(ResolveClientSecret()) &&
        !string.IsNullOrWhiteSpace(ResolveRefreshToken());
}
