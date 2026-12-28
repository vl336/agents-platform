using System.Text.Json;
using Shared.Protocol;

namespace PodRunner.Integrations;

/// <summary>
/// Parses ephemeral <see cref="GoogleWorkspacePodConfig"/> inside PodRunner and writes
/// an isolated MCP server settings file for <c>agy --settings</c> when a Google Workspace MCP server is configured.
/// </summary>
public static class GoogleWorkspacePodRuntime
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public static GoogleWorkspacePodConfig? TryParse(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return null;
        }

        try
        {
            var cfg = JsonSerializer.Deserialize<GoogleWorkspacePodConfig>(configJson, JsonOptions);
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.AccessToken))
            {
                return null;
            }

            return cfg;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes a session-only MCP settings file for <c>agy --settings</c> with restricted <c>0600</c> permissions on Unix.
    /// Returns <c>null</c> if no MCP server command is configured.
    /// </summary>
    public static string? WriteMcpSettingsFile(string homeDirectory, GoogleWorkspacePodConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(config.McpServerCommand))
        {
            return null;
        }

        var dir = Path.Combine(homeDirectory, ".config", "antigravity-cli");
        Directory.CreateDirectory(dir);

        var settingsPath = Path.Combine(dir, "google-workspace-mcp.json");
        var settingsPayload = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["google-workspace"] = new
                {
                    command = config.McpServerCommand,
                    args = config.McpServerArgs ?? [],
                    env = new Dictionary<string, string>
                    {
                        [ProtocolConstants.GoogleWorkspaceAccessTokenEnvironmentVariable] = config.AccessToken,
                        ["GOOGLE_DOCS_API_BASE_URL"] = config.DocsApiBaseUrl,
                        ["GOOGLE_DRIVE_API_BASE_URL"] = config.DriveApiBaseUrl
                    }
                }
            }
        };

        var json = JsonSerializer.Serialize(settingsPayload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(settingsPath, json);

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(settingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Best effort.
            }
        }

        return settingsPath;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions();
        ProtocolJson.Configure(opts);
        return opts;
    }
}
