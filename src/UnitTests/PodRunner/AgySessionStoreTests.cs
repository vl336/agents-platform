using System.IO.Compression;
using System.Text;
using System.Text.Json;
using PodRunner.Harness;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class AgySessionStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"agy-session-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void CaptureAndRestore_RoundTripsAllowedAgyFiles_AndExcludesLogsAndCaches()
    {
        var sourceHome = Path.Combine(_tempRoot, "home-source");
        var targetHome = Path.Combine(_tempRoot, "home-target");

        var agyDir = Path.Combine(sourceHome, ".gemini", "antigravity-cli");
        var logsDir = Path.Combine(agyDir, "logs");
        var unrelatedDir = Path.Combine(sourceHome, ".ssh");
        Directory.CreateDirectory(agyDir);
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(unrelatedDir);

        File.WriteAllText(Path.Combine(agyDir, "oauth_creds.json"), """{"refresh_token":"tok-123"}""");
        File.WriteAllText(Path.Combine(agyDir, "debug.log"), "should-not-be-captured");
        File.WriteAllText(Path.Combine(logsDir, "cli.txt"), "should-not-be-captured");
        File.WriteAllText(Path.Combine(unrelatedDir, "id_rsa"), "unrelated-secret");

        var bundle = AgySessionStore.CaptureBundle(sourceHome);
        Assert.NotNull(bundle);

        var restoredCount = AgySessionStore.RestoreBundle(targetHome, bundle!);
        Assert.Equal(1, restoredCount);

        var restoredCreds = Path.Combine(targetHome, ".gemini", "antigravity-cli", "oauth_creds.json");
        Assert.True(File.Exists(restoredCreds));
        Assert.Equal("""{"refresh_token":"tok-123"}""", File.ReadAllText(restoredCreds));
        Assert.False(File.Exists(Path.Combine(targetHome, ".gemini", "antigravity-cli", "debug.log")));
        Assert.False(File.Exists(Path.Combine(targetHome, ".gemini", "antigravity-cli", "logs", "cli.txt")));
        Assert.False(File.Exists(Path.Combine(targetHome, ".ssh", "id_rsa")));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData(".gemini/antigravity-cli/../../escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData(".ssh/authorized_keys")]
    public void RestoreBundle_RejectsPathTraversalAndDisallowedRoots(string maliciousPath)
    {
        var targetHome = Path.Combine(_tempRoot, "home-malicious");
        var bundle = BuildRawBundle(new Dictionary<string, string>
        {
            [maliciousPath] = Convert.ToBase64String(Encoding.UTF8.GetBytes("pwned"))
        });

        Assert.Throws<InvalidDataException>(() => AgySessionStore.RestoreBundle(targetHome, bundle));
    }

    [Fact]
    public void RestoreBundle_RejectsOversizedOrCorruptPayload()
    {
        var targetHome = Path.Combine(_tempRoot, "home-corrupt");

        Assert.Throws<InvalidDataException>(() => AgySessionStore.RestoreBundle(targetHome, "not-valid-base64!!!"));
        Assert.Throws<InvalidDataException>(() =>
            AgySessionStore.RestoreBundle(targetHome, new string('A', ProtocolConstants.MaxSessionBundleBytes + 16)));
    }

    [Fact]
    public void RestoreBundle_RejectsNullEntryContent()
    {
        var targetHome = Path.Combine(_tempRoot, "home-null-entry");
        var rawJson = """{"version":1,"files":{".gemini/antigravity-cli/session.json":null}}"""u8.ToArray();
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(rawJson, 0, rawJson.Length);
        }

        var bundle = Convert.ToBase64String(ms.ToArray());
        Assert.Throws<InvalidDataException>(() => AgySessionStore.RestoreBundle(targetHome, bundle));
    }

    private static string BuildRawBundle(IDictionary<string, string> files)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, files });
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(json, 0, json.Length);
        }

        return Convert.ToBase64String(ms.ToArray());
    }
}
