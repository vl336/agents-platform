using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Services;

namespace UnitTests.PodRunner;

public sealed class GitWorkspacePreparerTests : IDisposable
{
    private readonly string _tempDir;

    public GitWorkspacePreparerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"git-preparer-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("--upload-pack=evil")]
    [InlineData("ssh://git@github.com/vl336/agents-platform.git")]
    [InlineData("git://github.com/vl336/agents-platform.git")]
    [InlineData("file:///tmp/repo.git")]
    [InlineData("git@github.com:vl336/agents-platform.git")]
    [InlineData("/local/path/repo")]
    public async Task PrepareAsync_InvalidOrNonHttpRepositoryUrl_FailsValidation(string repoUrl)
    {
        var preparer = new GitWorkspacePreparer(NullLogger<GitWorkspacePreparer>.Instance);
        var result = await preparer.PrepareAsync(new WorkspacePrepareRequest(
            _tempDir,
            repoUrl,
            "main",
            new Dictionary<string, string>()));

        Assert.False(result.Succeeded);
        Assert.Equal("REPOSITORY_URL_INVALID", result.ErrorCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("@")]
    [InlineData("-c")]
    [InlineData("feature..bad")]
    [InlineData("feature bad")]
    [InlineData("feature:bad")]
    [InlineData(".hidden")]
    [InlineData("foo/.bar")]
    [InlineData("main.lock")]
    [InlineData("feature/sub.lock")]
    public async Task PrepareAsync_InvalidBranchName_FailsValidation(string branchName)
    {
        var preparer = new GitWorkspacePreparer(NullLogger<GitWorkspacePreparer>.Instance);
        var result = await preparer.PrepareAsync(new WorkspacePrepareRequest(
            _tempDir,
            "https://example.invalid/repo.git",
            branchName,
            new Dictionary<string, string>()));

        Assert.False(result.Succeeded);
        Assert.Equal("BRANCH_NAME_INVALID", result.ErrorCode);
    }

    [Fact]
    public async Task PrepareAsync_NonEmptyNonGitDirectory_FailsWithWorkspaceNotEmpty()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "stray-file.txt"), "hello");

        var preparer = new GitWorkspacePreparer(NullLogger<GitWorkspacePreparer>.Instance);
        var result = await preparer.PrepareAsync(new WorkspacePrepareRequest(
            _tempDir,
            "https://example.invalid/repo.git",
            "main",
            new Dictionary<string, string>()));

        Assert.False(result.Succeeded);
        Assert.Equal("WORKSPACE_NOT_EMPTY", result.ErrorCode);
    }

    [Fact]
    public void SanitizeUrl_RedactsCredentials()
    {
        var sanitized = GitWorkspacePreparer.SanitizeUrl("https://user:ghp_secret123@github.com/vl336/agents-platform.git");

        Assert.DoesNotContain("ghp_secret123", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("user", sanitized, StringComparison.Ordinal);
        Assert.Contains("github.com/vl336/agents-platform.git", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizeLine_RedactsRepoAndProxyCredentials()
    {
        var line = "fatal: unable to access 'https://bot:ghp_topsecret@github.com/org/repo.git/': Failed to connect to proxy http://proxyuser:proxypass@sing-box:10801 (token ghp_topsecret)";
        var sanitized = GitWorkspacePreparer.SanitizeLine(line, ["bot:ghp_topsecret", "ghp_topsecret", "proxypass"]);

        Assert.DoesNotContain("ghp_topsecret", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("proxypass", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("proxyuser", sanitized, StringComparison.Ordinal);
        Assert.Contains("github.com/org/repo.git", sanitized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://github.com/vl336/agents-platform.git", "https://github.com/vl336/agents-platform", true)]
    [InlineData("https://user:tok1@github.com/vl336/agents-platform.git/", "https://user:tok2@github.com/vl336/agents-platform.git", true)]
    [InlineData("https://github.com/vl336/repo-a.git", "https://github.com/vl336/repo-b.git", false)]
    public void AreEquivalentRepoUrls_HandlesDotGitSuffixAndCredentials(string left, string right, bool expected)
    {
        Assert.Equal(expected, GitWorkspacePreparer.AreEquivalentRepoUrls(left, right));
    }
}
