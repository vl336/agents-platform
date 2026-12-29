namespace TestSupport;

/// <summary>
/// Creates a temporary bare Git repository with dumb-HTTP metadata (<c>git update-server-info</c>)
/// so <c>git clone</c>/<c>fetch</c> work hermetically through the test proxy with no external network.
/// </summary>
public sealed class LocalGitRepository : IDisposable
{
    public const string DefaultHost = "git.test.invalid";
    public const string DefaultUrlPrefix = "/repo.git";

    private readonly string _rootDir;
    private bool _disposed;

    public string BareRepoPath { get; }

    public string CloneUrl => $"http://{DefaultHost}{DefaultUrlPrefix}";

    private LocalGitRepository(string rootDir, string bareRepoPath)
    {
        _rootDir = rootDir;
        BareRepoPath = bareRepoPath;
    }

    public static async Task<LocalGitRepository> CreateAsync(
        string branchName = "main",
        string initialFileName = "README.md",
        string initialFileContent = "# Test Repo\n",
        CancellationToken cancellationToken = default)
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"local-git-{Guid.NewGuid():N}");
        var workDir = Path.Combine(rootDir, "work");
        var bareDir = Path.Combine(rootDir, "repo.git");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(bareDir);

        await ProcessRunner.EnsureSuccessAsync("git", ["init", "-b", branchName], workDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.EnsureSuccessAsync("git", ["config", "user.email", "test@example.invalid"], workDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.EnsureSuccessAsync("git", ["config", "user.name", "Test Bot"], workDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(workDir, initialFileName), initialFileContent, cancellationToken)
            .ConfigureAwait(false);

        await ProcessRunner.EnsureSuccessAsync("git", ["add", "."], workDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.EnsureSuccessAsync("git", ["commit", "-m", "Initial commit"], workDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        await ProcessRunner.EnsureSuccessAsync("git", ["clone", "--bare", workDir, bareDir], rootDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.EnsureSuccessAsync("git", ["update-server-info"], bareDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return new LocalGitRepository(rootDir, bareDir);
    }

    public async Task AddCommitAsync(
        string branchName,
        string fileName,
        string content,
        string message = "Update file",
        CancellationToken cancellationToken = default)
    {
        var workDir = Path.Combine(_rootDir, "work");
        await ProcessRunner.EnsureSuccessAsync("git", ["checkout", "-B", branchName], workDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(workDir, fileName), content, cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.EnsureSuccessAsync("git", ["add", fileName], workDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.EnsureSuccessAsync("git", ["commit", "-m", message], workDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.EnsureSuccessAsync("git", ["push", "--force", BareRepoPath, branchName], workDir, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.EnsureSuccessAsync("git", ["update-server-info"], BareRepoPath, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
