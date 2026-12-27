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
    public async Task PrepareAsync_InvalidRepositoryUrl_FailsValidation(string repoUrl)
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
    [InlineData("-c")]
    [InlineData("feature..bad")]
    [InlineData("feature bad")]
    [InlineData("feature:bad")]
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
}
