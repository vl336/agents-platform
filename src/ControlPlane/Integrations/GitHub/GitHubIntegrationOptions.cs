using ControlPlane.Data;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace ControlPlane.Integrations.GitHub;

public sealed class GitHubIntegrationOptions
{
    public const string SectionName = "Integrations:GitHub";

    public const string ProviderName = "github";
    public const string BotCommentMarker = "<!-- agents-platform-bot -->";

    public string? WebhookSecret { get; set; }

    public string? ApiToken { get; set; }

    public string ApiBaseUrl { get; set; } = "https://api.github.com";

    /// <summary>
    /// Explicit allowlist of GitHub repositories ("owner/repo") permitted to trigger tasks.
    /// Fail-closed: empty list rejects all repositories.
    /// </summary>
    public List<string> AllowedRepositories { get; set; } = [];

    /// <summary>
    /// Labels that trigger task creation/resumption on <c>issues.labeled</c> and <c>pull_request.labeled</c>.
    /// </summary>
    public List<string> TriggerLabels { get; set; } = ["agent", "ai-agent"];

    /// <summary>
    /// Mention command in issue/PR comments (e.g. "@agent").
    /// </summary>
    public string TriggerMention { get; set; } = "@agent";

    /// <summary>
    /// GitHub <c>author_association</c> values permitted to trigger agent runs via comments
    /// (prevents arbitrary external users on public repositories from triggering sandboxes).
    /// </summary>
    public List<string> AllowedAuthorAssociations { get; set; } = ["OWNER", "MEMBER", "COLLABORATOR"];

    /// <summary>
    /// Optional explicit allowlist of GitHub sender logins permitted to trigger tasks.
    /// </summary>
    public List<string> AllowedSenders { get; set; } = [];

    public string DefaultProxyProfile { get; set; } = ControlPlaneDatabaseMigrator.DefaultProxyProfileName;

    public HarnessType DefaultHarnessType { get; set; } = HarnessType.Agy;

    public Guid? DefaultHarnessProfileId { get; set; }

    public string DefaultBranchPrefix { get; set; } = "agent/issue-";

    /// <summary>
    /// Per-repository least-privilege sandbox tokens (key: "owner/repo", value: fine-grained PAT or GitHub App token).
    /// </summary>
    public Dictionary<string, string> RepositorySandboxTokens { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional fallback sandbox token used only for repositories in <see cref="AllowedRepositories"/>.
    /// </summary>
    public string? DefaultSandboxToken { get; set; }

    public string? ResolveWebhookSecret() =>
        !string.IsNullOrWhiteSpace(WebhookSecret)
            ? WebhookSecret.Trim()
            : Environment.GetEnvironmentVariable("GITHUB_WEBHOOK_SECRET")?.Trim();

    public string? ResolveApiToken() =>
        !string.IsNullOrWhiteSpace(ApiToken)
            ? ApiToken.Trim()
            : Environment.GetEnvironmentVariable("GITHUB_API_TOKEN")?.Trim();

    public bool IsRepositoryAllowed(string? repositoryFullName) =>
        !string.IsNullOrWhiteSpace(repositoryFullName) &&
        AllowedRepositories.Any(r => string.Equals(r?.Trim(), repositoryFullName.Trim(), StringComparison.OrdinalIgnoreCase));
}

public sealed class GitHubSandboxTokenProvider(
    IOptions<GitHubIntegrationOptions> optionsAccessor) : ISandboxVcsTokenProvider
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
        var repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];

        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo))
        {
            return false;
        }

        repoFullName = $"{owner}/{repo}";
        return true;
    }
}
