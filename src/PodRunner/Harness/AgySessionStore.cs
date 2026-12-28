using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Shared.Protocol;

namespace PodRunner.Harness;

/// <summary>
/// Serializes and restores Antigravity CLI (<c>agy</c>) authentication/session files under <c>$HOME</c>
/// as a compact GZip + Base64 bundle suitable for encrypted storage in ControlPlane.
/// </summary>
public static class AgySessionStore
{
    public const int CurrentBundleVersion = 1;
    public const int MaxFileCount = 64;
    public const int MaxDecompressedJsonBytes = 512 * 1024;
    public const int MaxSingleFileBytes = 128 * 1024;

    private static readonly string[] AllowedRelativeRoots =
    [
        ".gemini/antigravity-cli",
        ".config/antigravity-cli",
        ".local/share/antigravity-cli"
    ];

    private static readonly string[] ExcludedDirectoryNames =
    [
        "cache",
        "caches",
        "logs",
        "tmp",
        "temp"
    ];

    private static readonly string[] ExcludedFileExtensions =
    [
        ".log",
        ".tmp",
        ".lock"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Captures session files from known <c>agy</c> directories under <paramref name="homeDirectory"/>.
    /// Returns <c>null</c> if no session files exist yet.
    /// </summary>
    public static string? CaptureBundle(string homeDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);

        var normalizedHome = Path.GetFullPath(homeDirectory);
        if (!Directory.Exists(normalizedHome))
        {
            return null;
        }

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        long totalRawBytes = 0;

        foreach (var relativeRoot in AllowedRelativeRoots)
        {
            var rootPath = Path.Combine(normalizedHome, relativeRoot.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(rootPath))
            {
                continue;
            }

            CollectDirectoryFiles(normalizedHome, rootPath, files, ref totalRawBytes);
        }

        if (files.Count == 0)
        {
            return null;
        }

        var payload = new AgySessionBundlePayload(CurrentBundleVersion, files);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (jsonBytes.Length > MaxDecompressedJsonBytes)
        {
            throw new InvalidOperationException(
                $"Captured agy session JSON exceeds MaxDecompressedJsonBytes ({MaxDecompressedJsonBytes} bytes).");
        }

        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(jsonBytes, 0, jsonBytes.Length);
        }

        var encoded = Convert.ToBase64String(output.ToArray());
        if (Encoding.UTF8.GetByteCount(encoded) > ProtocolConstants.MaxSessionBundleBytes)
        {
            throw new InvalidOperationException(
                $"Captured agy session bundle exceeds MaxSessionBundleBytes ({ProtocolConstants.MaxSessionBundleBytes} bytes).");
        }

        return encoded;
    }

    /// <summary>
    /// Restores a previously captured <c>agy</c> session bundle into <paramref name="homeDirectory"/>.
    /// Enforces strict path-traversal protection and restricts file permissions to <c>0600</c> on Unix.
    /// </summary>
    public static int RestoreBundle(string homeDirectory, string bundleBase64)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleBase64);

        if (Encoding.UTF8.GetByteCount(bundleBase64) > ProtocolConstants.MaxSessionBundleBytes)
        {
            throw new InvalidDataException(
                $"Session bundle exceeds MaxSessionBundleBytes ({ProtocolConstants.MaxSessionBundleBytes} bytes).");
        }

        byte[] compressed;
        try
        {
            compressed = Convert.FromBase64String(bundleBase64.Trim());
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("Session bundle is not valid Base64.", ex);
        }

        var jsonBytes = DecompressBounded(compressed, MaxDecompressedJsonBytes);
        AgySessionBundlePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<AgySessionBundlePayload>(jsonBytes, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Session bundle JSON is malformed.", ex);
        }

        if (payload is null || payload.Version != CurrentBundleVersion || payload.Files is null)
        {
            throw new InvalidDataException("Unsupported or empty session bundle payload.");
        }

        if (payload.Files.Count > MaxFileCount)
        {
            throw new InvalidDataException($"Session bundle contains too many files ({payload.Files.Count} > {MaxFileCount}).");
        }

        var normalizedHome = Path.GetFullPath(homeDirectory);
        var homePrefix = normalizedHome.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedHome
            : normalizedHome + Path.DirectorySeparatorChar;

        Directory.CreateDirectory(normalizedHome);

        var restoredCount = 0;
        foreach (var (relativePath, contentBase64) in payload.Files)
        {
            ValidateRelativePath(relativePath);

            var targetPath = Path.GetFullPath(Path.Combine(normalizedHome, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(homePrefix, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Session bundle path '{relativePath}' escapes home directory.");
            }

            if (contentBase64 is null)
            {
                throw new InvalidDataException($"Session bundle entry '{relativePath}' has null content.");
            }

            byte[] content;
            try
            {
                content = Convert.FromBase64String(contentBase64);
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException($"Session bundle entry '{relativePath}' has invalid Base64 content.", ex);
            }

            if (content.Length > MaxSingleFileBytes)
            {
                throw new InvalidDataException($"Session bundle entry '{relativePath}' exceeds MaxSingleFileBytes ({MaxSingleFileBytes}).");
            }

            var targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir))
            {
                EnsureDirectoryWithRestrictedPermissions(targetDir, normalizedHome);
            }

            var targetInfo = new FileInfo(targetPath);
            if (targetInfo.LinkTarget is not null ||
                (targetInfo.Exists && targetInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                throw new InvalidDataException($"Target session path '{relativePath}' is a symbolic link.");
            }

            WriteRestrictedFile(targetPath, content);
            restoredCount++;
        }

        return restoredCount;
    }

    private static void CollectDirectoryFiles(
        string normalizedHome,
        string directoryPath,
        SortedDictionary<string, string> files,
        ref long totalRawBytes)
    {
        var dirInfo = new DirectoryInfo(directoryPath);
        if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return;
        }

        foreach (var entry in dirInfo.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            if (entry is DirectoryInfo subDir)
            {
                if (ExcludedDirectoryNames.Contains(subDir.Name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                CollectDirectoryFiles(normalizedHome, subDir.FullName, files, ref totalRawBytes);
                continue;
            }

            if (entry is FileInfo file)
            {
                if (ExcludedFileExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase) ||
                    file.Name.StartsWith("google-workspace-mcp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (file.Length > MaxSingleFileBytes)
                {
                    continue;
                }

                if (files.Count >= MaxFileCount)
                {
                    throw new InvalidOperationException($"Captured agy session exceeds MaxFileCount ({MaxFileCount}).");
                }

                var relativePath = Path.GetRelativePath(normalizedHome, file.FullName).Replace('\\', '/');
                ValidateRelativePath(relativePath);

                var bytes = File.ReadAllBytes(file.FullName);
                totalRawBytes += bytes.Length;
                if (totalRawBytes > MaxDecompressedJsonBytes)
                {
                    throw new InvalidOperationException("Captured agy session exceeds maximum total raw size.");
                }

                files[relativePath] = Convert.ToBase64String(bytes);
            }
        }
    }

    private static void ValidateRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.Contains('\0') ||
            relativePath.Contains('\\') ||
            relativePath.StartsWith('/') ||
            relativePath.EndsWith('/'))
        {
            throw new InvalidDataException($"Invalid relative path in session bundle: '{relativePath}'.");
        }

        var segments = relativePath.Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment) || segment is "." or "..")
            {
                throw new InvalidDataException($"Path traversal segment detected in session bundle: '{relativePath}'.");
            }
        }

        var isAllowed = AllowedRelativeRoots.Any(root =>
            relativePath.StartsWith(root + "/", StringComparison.Ordinal));
        if (!isAllowed)
        {
            throw new InvalidDataException($"Session bundle path '{relativePath}' is outside allowed agy directories.");
        }
    }

    private static byte[] DecompressBounded(byte[] compressed, int maxBytes)
    {
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();

        var buffer = new byte[4096];
        int read;
        while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > maxBytes)
            {
                throw new InvalidDataException($"Decompressed session bundle exceeds {maxBytes} bytes.");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static void EnsureDirectoryWithRestrictedPermissions(string targetDir, string homeRoot)
    {
        var normalizedHome = Path.GetFullPath(homeRoot);
        var normalizedTarget = Path.GetFullPath(targetDir);

        // Verify no existing ancestor between homeRoot and targetDir is a symlink/reparse point.
        var relative = Path.GetRelativePath(normalizedHome, normalizedTarget);
        var walk = normalizedHome;
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..")
            {
                continue;
            }

            walk = Path.Combine(walk, part);
            if (Directory.Exists(walk) && new DirectoryInfo(walk).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidDataException($"Session directory '{walk}' is a symbolic link.");
            }
        }

        Directory.CreateDirectory(normalizedTarget);
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var current = normalizedTarget;
        while (current.StartsWith(normalizedHome, StringComparison.Ordinal) &&
               !string.Equals(current, normalizedHome, StringComparison.Ordinal))
        {
            try
            {
                File.SetUnixFileMode(
                    current,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // Best effort on filesystems that restrict chmod.
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent;
        }
    }

    private static void WriteRestrictedFile(string filePath, byte[] content)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(filePath, content);
            return;
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };

        using (var fs = new FileStream(filePath, options))
        {
            fs.Write(content);
        }

        TrySetRestrictedFileMode(filePath);
    }

    private static void TrySetRestrictedFileMode(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Best effort on filesystems that restrict chmod.
        }
    }

    private sealed record AgySessionBundlePayload(
        int Version,
        IDictionary<string, string> Files);
}
