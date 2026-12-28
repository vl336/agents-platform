using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Integrations.GitHub;

/// <summary>
/// Publishes agent status updates and replies back to GitHub Issues and Pull Requests.
/// </summary>
public sealed partial class GitHubApiClient(
    IHttpClientFactory httpClientFactory,
    IOptions<GitHubIntegrationOptions> optionsAccessor,
    ILogger<GitHubApiClient> logger) : IIssueTrackerAdapter
{
    public const string HttpClientName = "GitHubApi";

    [GeneratedRegex(@"^[a-zA-Z0-9._-]+/[a-zA-Z0-9._-]+$", RegexOptions.Compiled)]
    private static partial Regex RepoFullNameRegex();

    public string ProviderName => GitHubIntegrationOptions.ProviderName;

    public async Task PostCommentAsync(
        ExternalTaskRef target,
        string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);

        if (!RepoFullNameRegex().IsMatch(target.RepositoryFullName))
        {
            throw new ArgumentException($"Invalid GitHub repository name '{target.RepositoryFullName}'.", nameof(target));
        }

        if (target.IssueNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(target), "IssueNumber must be > 0.");
        }

        var options = optionsAccessor.Value;
        var token = options.ResolveApiToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            logger.LogWarning(
                "Skipping GitHub comment publish for {Repo}#{Number}: GITHUB_API_TOKEN is not configured.",
                target.RepositoryFullName,
                target.IssueNumber);
            return;
        }

        var baseUrl = string.IsNullOrWhiteSpace(options.ApiBaseUrl)
            ? "https://api.github.com"
            : options.ApiBaseUrl.Trim().TrimEnd('/');

        var requestUri = $"{baseUrl}/repos/{target.RepositoryFullName}/issues/{target.IssueNumber}/comments";
        var markedBody = body.Contains(GitHubIntegrationOptions.BotCommentMarker, StringComparison.Ordinal)
            ? body
            : $"{GitHubIntegrationOptions.BotCommentMarker}\n{body}";

        var client = httpClientFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("agents-platform-control-plane", "1.0"));
        request.Content = JsonContent.Create(new { body = markedBody });

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var preview = errBody.Length > 300 ? errBody[..300] : errBody;
            throw new HttpRequestException(
                $"GitHub API returned {(int)response.StatusCode} posting comment to {target.RepositoryFullName}#{target.IssueNumber}: {preview}",
                null,
                response.StatusCode);
        }

        logger.LogInformation(
            "Published GitHub comment to {Repo}#{Number}.",
            target.RepositoryFullName,
            target.IssueNumber);
    }
}
