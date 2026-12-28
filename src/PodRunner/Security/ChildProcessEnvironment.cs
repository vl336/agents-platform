using System.Collections;
using System.Diagnostics;
using Shared.Protocol;

namespace PodRunner.Security;

/// <summary>
/// Builds a strict allowlist-only environment for child processes (agent harness, git, gh)
/// so that PodRunner's service token (RUNNER_AUTH_TOKEN) and other parent secrets never leak.
/// </summary>
public static class ChildProcessEnvironment
{
    private static readonly StringComparer KeyComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly HashSet<string> DefaultAllowedKeys = new(
        OperatingSystem.IsWindows()
            ? [
                "PATH",
                "HOME",
                "USER",
                "LOGNAME",
                "LANG",
                "LC_ALL",
                "LC_CTYPE",
                "TERM",
                "TZ",
                "TMPDIR",
                "TEMP",
                "TMP",
                "XDG_CONFIG_HOME",
                "XDG_CACHE_HOME",
                "XDG_DATA_HOME",
                "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT",
                "SSL_CERT_FILE",
                "SSL_CERT_DIR",
                ProtocolConstants.GitHubTokenEnvironmentVariable,
                "SYSTEMROOT",
                "WINDIR",
                "COMSPEC",
                "PATHEXT",
                "USERPROFILE",
                "LOCALAPPDATA",
                "APPDATA",
                "PROGRAMDATA",
                "NUMBER_OF_PROCESSORS",
                "OS"
            ]
            : [
                "PATH",
                "HOME",
                "USER",
                "LOGNAME",
                "SHELL",
                "LANG",
                "LC_ALL",
                "LC_CTYPE",
                "TERM",
                "TZ",
                "TMPDIR",
                "TEMP",
                "TMP",
                "XDG_CONFIG_HOME",
                "XDG_CACHE_HOME",
                "XDG_DATA_HOME",
                "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT",
                "SSL_CERT_FILE",
                "SSL_CERT_DIR",
                ProtocolConstants.GitHubTokenEnvironmentVariable
            ],
        KeyComparer);

    private static readonly HashSet<string> ForbiddenKeys = new(
        [
            ProtocolConstants.TokenEnvironmentVariable,
            ProtocolConstants.SessionBundleEnvironmentVariable,
            ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable
        ],
        StringComparer.OrdinalIgnoreCase);

    public static IReadOnlySet<string> DefaultAllowlist => DefaultAllowedKeys;

    public static Dictionary<string, string> Build(
        IReadOnlyDictionary<string, string?>? parentEnvironment = null,
        IReadOnlyDictionary<string, string>? extraVariables = null,
        IReadOnlyCollection<string>? additionalAllowedKeys = null)
    {
        var allowedKeys = new HashSet<string>(DefaultAllowedKeys, KeyComparer);
        if (additionalAllowedKeys is not null)
        {
            foreach (var key in additionalAllowedKeys)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                var trimmed = key.Trim();
                if (ForbiddenKeys.Contains(trimmed))
                {
                    throw new ArgumentException(
                        $"Environment variable '{trimmed}' is forbidden from being exposed to child processes.",
                        nameof(additionalAllowedKeys));
                }

                allowedKeys.Add(trimmed);
            }
        }

        var result = new Dictionary<string, string>(KeyComparer);
        var source = parentEnvironment ?? ReadCurrentProcessEnvironment();

        foreach (var (key, value) in source)
        {
            if (value is null || ForbiddenKeys.Contains(key.Trim()) || !allowedKeys.Contains(key))
            {
                continue;
            }

            result[key] = value;
        }

        if (extraVariables is not null)
        {
            foreach (var (key, value) in extraVariables)
            {
                if (string.IsNullOrWhiteSpace(key) || value is null)
                {
                    continue;
                }

                var trimmed = key.Trim();
                if (ForbiddenKeys.Contains(trimmed))
                {
                    throw new ArgumentException(
                        $"Environment variable '{trimmed}' is forbidden from being exposed to child processes.",
                        nameof(extraVariables));
                }

                result[trimmed] = value;
            }
        }

        return result;
    }

    public static ProcessStartInfo CreateStartInfo(
        string fileName,
        IEnumerable<string>? arguments = null,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? extraVariables = null,
        IReadOnlyCollection<string>? additionalAllowedKeys = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        if (arguments is not null)
        {
            foreach (var arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }
        }

        startInfo.Environment.Clear();
        foreach (var (key, value) in Build(extraVariables: extraVariables, additionalAllowedKeys: additionalAllowedKeys))
        {
            startInfo.Environment[key] = value;
        }

        return startInfo;
    }

    private static Dictionary<string, string?> ReadCurrentProcessEnvironment()
    {
        var env = new Dictionary<string, string?>(KeyComparer);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key)
            {
                env[key] = entry.Value as string;
            }
        }

        return env;
    }
}
