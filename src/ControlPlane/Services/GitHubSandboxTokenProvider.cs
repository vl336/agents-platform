using Microsoft.Extensions.Options;

namespace ControlPlane.Services;

public sealed class GitHubSandboxTokenOptions
{
    public const string SectionName = "Integrations:GitHub";

    /// <summary>
    /// Explicit allowlist of GitHub repositories ("owner/repo") allowed to use <see cref="DefaultSandboxToken"/>
    /// or <c>GITHUB_SANDBOX_TOKEN</c>.
    /// </summary>
    public List<string> AllowedRepositories { get; set; } = [];

    /// <summary>
    /// Per-repository least-privilege sandbox tokens (key: "owner/repo", value: fine-grained PAT or GitHub App token).
    /// Note: Kubernetes Secret/ConfigMap keys forbid '/', so in Kubernetes prefer
    /// <see cref="AllowedRepositories"/> + <c>GITHUB_SANDBOX_TOKEN</c> (or JSON configuration).
    /// </summary>
    public Dictionary<string, string> RepositorySandboxTokens { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional fallback sandbox token used only for repositories in <see cref="AllowedRepositories"/>.
    /// </summary>
    public string? DefaultSandboxToken { get; set; }

    public bool IsRepositoryAllowed(string? repositoryFullName) =>
        !string.IsNullOrWhiteSpace(repositoryFullName) &&
        AllowedRepositories.Any(r => string.Equals(r?.Trim(), repositoryFullName.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Resolves a least-privilege repository-scoped GitHub token to inject into sandbox pods as <c>GH_TOKEN</c>.
/// </summary>
public sealed class GitHubSandboxTokenProvider(
    IOptions<GitHubSandboxTokenOptions> optionsAccessor)
{
    public string? ResolveTokenForRepository(string repositoryUrl)
    {
        if (string.IsNullOrWhiteSpace(repositoryUrl))
        {
            return null;
        }

        if (!TryExtractGitHubRepoFullName(repositoryUrl, out var repoFullName))
        {
            return null;
        }

        var options = optionsAccessor.Value;
        foreach (var (key, value) in options.RepositorySandboxTokens)
        {
            if (string.Equals(key?.Trim(), repoFullName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        if (options.IsRepositoryAllowed(repoFullName))
        {
            var fallback = !string.IsNullOrWhiteSpace(options.DefaultSandboxToken)
                ? options.DefaultSandboxToken.Trim()
                : Environment.GetEnvironmentVariable("GITHUB_SANDBOX_TOKEN")?.Trim();
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                return fallback;
            }
        }

        return null;
    }

    public static bool TryExtractGitHubRepoFullName(string repositoryUrl, out string repoFullName)
    {
        repoFullName = string.Empty;
        if (!Uri.TryCreate(repositoryUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return false;
        }

        var owner = segments[0];
        var repo = segments[1];
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            repo = repo[..^4];
        }

        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo))
        {
            return false;
        }

        repoFullName = $"{owner}/{repo}";
        return true;
    }
}
