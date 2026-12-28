using System.Text;
using System.Text.Json;
using ControlPlane.Data.Entities;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace ControlPlane.Integrations;

public sealed record ExternalTaskRef(
    string Provider,
    string RepositoryFullName,
    int IssueNumber,
    bool IsPullRequest);

public interface IIssueTrackerAdapter
{
    string ProviderName { get; }

    Task PostCommentAsync(
        ExternalTaskRef target,
        string body,
        CancellationToken cancellationToken = default);
}

public interface ISandboxVcsTokenProvider
{
    /// <summary>
    /// Resolves a least-privilege repository-scoped VCS token (e.g. GitHub fine-grained PAT)
    /// for injection into a sandbox Pod via its per-run Kubernetes Secret.
    /// Returns <c>null</c> if no token is configured for the target repository.
    /// </summary>
    string? ResolveTokenForRepository(string repositoryUrl);
}

public interface IIssueTrackerPublisher
{
    Task PublishRunCompletedAsync(
        AgentTask task,
        TaskRun run,
        string? lastAgentMessage,
        CancellationToken cancellationToken = default);

    Task PublishAuthRequiredAsync(
        AgentTask task,
        AuthRequiredEvent evt,
        CancellationToken cancellationToken = default);
}

public sealed class IssueTrackerPublisher(
    IEnumerable<IIssueTrackerAdapter> adapters,
    ILogger<IssueTrackerPublisher> logger) : IIssueTrackerPublisher
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly Dictionary<string, IIssueTrackerAdapter> _adapters =
        adapters.ToDictionary(a => a.ProviderName, StringComparer.OrdinalIgnoreCase);

    public async Task PublishRunCompletedAsync(
        AgentTask task,
        TaskRun run,
        string? lastAgentMessage,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveTarget(task, out var adapter, out var target))
        {
            return;
        }

        var body = FormatRunCompletedComment(run, lastAgentMessage);
        try
        {
            await adapter!.PostCommentAsync(target!, body, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Failed to publish run completion comment to {Provider} for task {TaskId} ({ExternalKey}).",
                task.ExternalProvider,
                task.Id,
                task.ExternalKey);
        }
    }

    public async Task PublishAuthRequiredAsync(
        AgentTask task,
        AuthRequiredEvent evt,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveTarget(task, out var adapter, out var target))
        {
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("### Agent Authorization Required");
        sb.AppendLine();
        sb.AppendLine("The agent requires interactive authorization before continuing this task.");
        sb.AppendLine($"- **Task ID:** `{task.Id}`");
        sb.AppendLine($"- **Request ID:** `{evt.RequestId}`");
        if (!string.IsNullOrWhiteSpace(evt.Instructions))
        {
            sb.AppendLine($"- **Instructions:** {evt.Instructions}");
        }

        sb.AppendLine();
        sb.AppendLine("Submit the authorization code via ControlPlane Operator API (`POST /api/tasks/{taskId}/auth-code`).");

        try
        {
            await adapter!.PostCommentAsync(target!, sb.ToString(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Failed to publish auth-required notice to {Provider} for task {TaskId} ({ExternalKey}).",
                task.ExternalProvider,
                task.Id,
                task.ExternalKey);
        }
    }

    private bool TryResolveTarget(
        AgentTask task,
        out IIssueTrackerAdapter? adapter,
        out ExternalTaskRef? target)
    {
        adapter = null;
        target = null;

        if (string.IsNullOrWhiteSpace(task.ExternalProvider) ||
            string.IsNullOrWhiteSpace(task.ExternalMetadataJson))
        {
            return false;
        }

        if (!_adapters.TryGetValue(task.ExternalProvider, out adapter))
        {
            return false;
        }

        try
        {
            target = JsonSerializer.Deserialize<ExternalTaskRef>(task.ExternalMetadataJson, JsonOptions);
            return target is not null &&
                   !string.IsNullOrWhiteSpace(target.RepositoryFullName) &&
                   target.IssueNumber > 0;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid ExternalMetadataJson on task {TaskId}.", task.Id);
            return false;
        }
    }

    private static string FormatRunCompletedComment(TaskRun run, string? lastAgentMessage)
    {
        var sb = new StringBuilder();
        var heading = run.Outcome switch
        {
            RunOutcome.Completed => "### Agent Run Completed",
            RunOutcome.Cancelled => "### Agent Run Cancelled",
            RunOutcome.TimedOut => "### Agent Run Timed Out",
            RunOutcome.ProxyCheckFailed => "### Agent Run Blocked (Proxy Check Failed)",
            _ => "### Agent Run Failed"
        };

        sb.AppendLine(heading);
        sb.AppendLine();
        sb.AppendLine($"- **Run ID:** `{run.Id}`");
        sb.AppendLine($"- **Outcome:** `{run.Outcome}`");
        if (!string.IsNullOrWhiteSpace(run.ErrorCode))
        {
            sb.AppendLine($"- **Error Code:** `{run.ErrorCode}`");
        }

        var responseText = !string.IsNullOrWhiteSpace(lastAgentMessage)
            ? lastAgentMessage.Trim()
            : run.Summary?.Trim() ?? run.ErrorMessage?.Trim();

        if (!string.IsNullOrWhiteSpace(responseText))
        {
            if (responseText.Length > 12_000)
            {
                responseText = responseText[..12_000] + "\n\n_(truncated)_";
            }

            sb.AppendLine();
            sb.AppendLine(responseText);
        }

        return sb.ToString();
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions();
        ProtocolJson.Configure(opts);
        return opts;
    }
}
