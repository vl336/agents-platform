using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ControlPlane.Data.Entities;
using Microsoft.Extensions.Hosting;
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
    void EnqueueRunCompleted(
        AgentTask task,
        TaskRun run,
        string? lastAgentMessage);

    void EnqueueAuthRequired(
        AgentTask task,
        AuthRequiredEvent evt);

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
    private const int MaxQueuedPublishes = 256;
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly Dictionary<string, IIssueTrackerAdapter> _adapters =
        adapters.ToDictionary(a => a.ProviderName, StringComparer.OrdinalIgnoreCase);

    private readonly Channel<Func<CancellationToken, Task>> _queue =
        Channel.CreateBounded<Func<CancellationToken, Task>>(new BoundedChannelOptions(MaxQueuedPublishes)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    internal ChannelReader<Func<CancellationToken, Task>> QueueReader => _queue.Reader;

    public void EnqueueRunCompleted(AgentTask task, TaskRun run, string? lastAgentMessage)
    {
        if (!TryResolveTarget(task, out _, out _))
        {
            return;
        }

        _queue.Writer.TryWrite(ct => PublishRunCompletedAsync(task, run, lastAgentMessage, ct));
    }

    public void EnqueueAuthRequired(AgentTask task, AuthRequiredEvent evt)
    {
        if (!TryResolveTarget(task, out _, out _))
        {
            return;
        }

        _queue.Writer.TryWrite(ct => PublishAuthRequiredAsync(task, evt, ct));
    }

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
        await PostWithRetryAsync(adapter!, target!, body, task.Id, task.ExternalProvider, task.ExternalKey, cancellationToken)
            .ConfigureAwait(false);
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

        await PostWithRetryAsync(adapter!, target!, sb.ToString(), task.Id, task.ExternalProvider, task.ExternalKey, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task PostWithRetryAsync(
        IIssueTrackerAdapter adapter,
        ExternalTaskRef target,
        string body,
        Guid taskId,
        string? provider,
        string? externalKey,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await adapter.PostCommentAsync(target, body, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt == 1)
            {
                logger.LogWarning(
                    ex,
                    "Transient error publishing comment to {Provider} for task {TaskId} ({ExternalKey}); retrying once.",
                    provider,
                    taskId,
                    externalKey);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "Failed to publish comment to {Provider} for task {TaskId} ({ExternalKey}).",
                    provider,
                    taskId,
                    externalKey);
            }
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

public sealed class IssueTrackerPublisherWorker(
    IssueTrackerPublisher publisher,
    ILogger<IssueTrackerPublisherWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var workItem in publisher.QueueReader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await workItem(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unhandled error in IssueTrackerPublisherWorker.");
            }
        }
    }
}
