using System.Text.Json;
using System.Text.RegularExpressions;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Shared.Protocol;

namespace ControlPlane.Integrations.GitHub;

public enum GitHubWebhookStatus
{
    Processed = 0,
    Duplicate = 1,
    Ignored = 2,
    Pong = 3
}

public sealed record GitHubWebhookResult(
    GitHubWebhookStatus Status,
    string Reason,
    Guid? TaskId = null,
    bool CreatedNewTask = false);

/// <summary>
/// Processes verified GitHub webhook deliveries (<c>issue_comment</c>, <c>issues</c>, <c>pull_request</c>),
/// enforcing delivery deduplication, repository/label/@mention trigger rules, and task creation/resumption.
/// </summary>
public sealed class GitHubWebhookHandler(
    IDbContextFactory<ControlPlaneDbContext> dbFactory,
    ITaskMessagingService messagingService,
    IOptions<GitHubIntegrationOptions> optionsAccessor,
    ILogger<GitHubWebhookHandler> logger,
    TimeProvider? timeProvider = null)
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<GitHubWebhookResult> HandleAsync(
        string deliveryId,
        string eventType,
        string rawPayload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);

        if (string.Equals(eventType, "ping", StringComparison.OrdinalIgnoreCase))
        {
            return new GitHubWebhookResult(GitHubWebhookStatus.Pong, "GitHub webhook ping acknowledged.");
        }

        if (eventType is not ("issue_comment" or "issues" or "pull_request"))
        {
            return new GitHubWebhookResult(GitHubWebhookStatus.Ignored, $"Unsupported event type '{eventType}'.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawPayload);
        }
        catch (JsonException)
        {
            return new GitHubWebhookResult(GitHubWebhookStatus.Ignored, "Malformed JSON payload.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            var options = optionsAccessor.Value;

            var repoFullName = GetNestedString(root, "repository", "full_name");
            var repoCloneUrl = GetNestedString(root, "repository", "clone_url")
                ?? (repoFullName is not null ? $"https://github.com/{repoFullName}.git" : null);

            if (string.IsNullOrWhiteSpace(repoFullName) || string.IsNullOrWhiteSpace(repoCloneUrl))
            {
                return new GitHubWebhookResult(GitHubWebhookStatus.Ignored, "Missing repository metadata.");
            }

            if (!options.IsRepositoryAllowed(repoFullName))
            {
                logger.LogInformation(
                    "Ignoring GitHub webhook {DeliveryId} for non-allowlisted repository '{Repo}'.",
                    deliveryId,
                    repoFullName);
                return new GitHubWebhookResult(GitHubWebhookStatus.Ignored, $"Repository '{repoFullName}' is not in AllowedRepositories.");
            }

            if (!TryExtractTrigger(eventType, root, options, out var trigger, out var ignoreReason))
            {
                return new GitHubWebhookResult(GitHubWebhookStatus.Ignored, ignoreReason ?? "Event did not match trigger rules.");
            }

            // Atomic deduplication on X-GitHub-Delivery before creating or resuming any task.
            var recorded = await TryRecordDeliveryAsync(deliveryId, eventType, repoFullName, cancellationToken)
                .ConfigureAwait(false);
            if (!recorded)
            {
                logger.LogInformation("Duplicate GitHub webhook delivery '{DeliveryId}' ignored.", deliveryId);
                return new GitHubWebhookResult(GitHubWebhookStatus.Duplicate, "Duplicate webhook delivery.");
            }

            var externalKey = $"{repoFullName}#{trigger!.IssueNumber}";
            var externalRef = new ExternalTaskRef(
                GitHubIntegrationOptions.ProviderName,
                repoFullName,
                trigger.IssueNumber,
                trigger.IsPullRequest);

            // Check if an AgentTask already exists for this Issue/PR.
            var existingTaskId = await FindExistingTaskIdAsync(externalKey, cancellationToken).ConfigureAwait(false);
            if (existingTaskId.HasValue)
            {
                await messagingService.SendUserMessageAsync(existingTaskId.Value, trigger.Prompt, cancellationToken)
                    .ConfigureAwait(false);
                await UpdateDeliveryTaskIdAsync(deliveryId, existingTaskId.Value, cancellationToken).ConfigureAwait(false);

                logger.LogInformation(
                    "GitHub webhook {DeliveryId} ({ExternalKey}) resumed existing task {TaskId}.",
                    deliveryId,
                    externalKey,
                    existingTaskId.Value);

                return new GitHubWebhookResult(
                    GitHubWebhookStatus.Processed,
                    "Resumed existing task with new message.",
                    TaskId: existingTaskId.Value,
                    CreatedNewTask: false);
            }

            // Create a new AgentTask bound to this Issue/PR.
            var (taskId, createdNew) = await CreateOrResumeTaskAsync(
                repoCloneUrl,
                externalKey,
                externalRef,
                trigger,
                options,
                cancellationToken).ConfigureAwait(false);

            await UpdateDeliveryTaskIdAsync(deliveryId, taskId, cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "GitHub webhook {DeliveryId} ({ExternalKey}) -> Task {TaskId} (createdNew={CreatedNew}).",
                deliveryId,
                externalKey,
                taskId,
                createdNew);

            return new GitHubWebhookResult(
                GitHubWebhookStatus.Processed,
                createdNew ? "Created new task from GitHub webhook." : "Resumed existing task with new message.",
                TaskId: taskId,
                CreatedNewTask: createdNew);
        }
    }

    private static bool TryExtractTrigger(
        string eventType,
        JsonElement root,
        GitHubIntegrationOptions options,
        out ParsedTrigger? trigger,
        out string? ignoreReason)
    {
        trigger = null;
        ignoreReason = null;

        var action = GetString(root, "action");
        var senderType = GetNestedString(root, "sender", "type");
        if (string.Equals(senderType, "Bot", StringComparison.OrdinalIgnoreCase))
        {
            ignoreReason = "Ignored bot-authored event.";
            return false;
        }

        if (eventType == "issue_comment")
        {
            if (!string.Equals(action, "created", StringComparison.OrdinalIgnoreCase))
            {
                ignoreReason = $"Ignored issue_comment action '{action}'.";
                return false;
            }

            var commentBody = GetNestedString(root, "comment", "body") ?? string.Empty;
            if (commentBody.Contains(GitHubIntegrationOptions.BotCommentMarker, StringComparison.Ordinal))
            {
                ignoreReason = "Ignored self-authored agents-platform bot comment.";
                return false;
            }

            if (!TryMatchMention(commentBody, options.TriggerMention, out var extractedPrompt))
            {
                ignoreReason = $"Comment does not mention '{options.TriggerMention}'.";
                return false;
            }

            if (!root.TryGetProperty("issue", out var issueElem) || issueElem.ValueKind != JsonValueKind.Object)
            {
                ignoreReason = "Missing issue payload.";
                return false;
            }

            var issueNumber = GetInt(issueElem, "number");
            if (issueNumber <= 0)
            {
                ignoreReason = "Invalid issue number.";
                return false;
            }

            var title = GetString(issueElem, "title") ?? $"GitHub #{issueNumber}";
            var isPr = issueElem.TryGetProperty("pull_request", out var prMarker) && prMarker.ValueKind == JsonValueKind.Object;
            var branchName = $"{options.DefaultBranchPrefix}{issueNumber}";

            var prompt = string.IsNullOrWhiteSpace(extractedPrompt)
                ? $"Work on GitHub {(isPr ? "PR" : "Issue")} #{issueNumber}: {title}"
                : extractedPrompt;

            trigger = new ParsedTrigger(
                IssueNumber: issueNumber,
                IsPullRequest: isPr,
                Title: Truncate($"[GH #{issueNumber}] {title}", 200),
                Prompt: prompt,
                BranchName: branchName);
            return true;
        }

        if (eventType is "issues" or "pull_request")
        {
            if (!string.Equals(action, "labeled", StringComparison.OrdinalIgnoreCase))
            {
                ignoreReason = $"Ignored {eventType} action '{action}'.";
                return false;
            }

            var labelName = GetNestedString(root, "label", "name");
            if (string.IsNullOrWhiteSpace(labelName) ||
                !options.TriggerLabels.Any(l => string.Equals(l?.Trim(), labelName.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                ignoreReason = $"Label '{labelName}' is not in TriggerLabels.";
                return false;
            }

            var itemKey = eventType == "pull_request" ? "pull_request" : "issue";
            if (!root.TryGetProperty(itemKey, out var itemElem) || itemElem.ValueKind != JsonValueKind.Object)
            {
                ignoreReason = $"Missing {itemKey} payload.";
                return false;
            }

            var number = GetInt(itemElem, "number");
            if (number <= 0)
            {
                ignoreReason = "Invalid issue/PR number.";
                return false;
            }

            var title = GetString(itemElem, "title") ?? $"GitHub #{number}";
            var body = GetString(itemElem, "body") ?? string.Empty;
            var isPr = eventType == "pull_request";
            var prHeadRef = isPr ? GetNestedString(itemElem, "head", "ref") : null;
            var branchName = !string.IsNullOrWhiteSpace(prHeadRef)
                ? prHeadRef.Trim()
                : $"{options.DefaultBranchPrefix}{number}";

            var prompt = string.IsNullOrWhiteSpace(body)
                ? $"Resolve GitHub {(isPr ? "PR" : "Issue")} #{number}: {title}"
                : $"Resolve GitHub {(isPr ? "PR" : "Issue")} #{number}: {title}\n\n{body}";

            trigger = new ParsedTrigger(
                IssueNumber: number,
                IsPullRequest: isPr,
                Title: Truncate($"[GH #{number}] {title}", 200),
                Prompt: prompt,
                BranchName: branchName);
            return true;
        }

        ignoreReason = "Unhandled event.";
        return false;
    }

    internal static bool TryMatchMention(string commentBody, string triggerMention, out string prompt)
    {
        prompt = string.Empty;
        if (string.IsNullOrWhiteSpace(commentBody) || string.IsNullOrWhiteSpace(triggerMention))
        {
            return false;
        }

        var escaped = Regex.Escape(triggerMention.Trim());
        var match = Regex.Match(commentBody, $@"(?i)(?:^|[\s(]){escaped}(?:\b|(?=\s|:|,|$))");
        if (!match.Success)
        {
            return false;
        }

        var afterMention = commentBody[(match.Index + match.Length)..].TrimStart(':', ',', ' ', '\t', '\r', '\n').Trim();
        prompt = string.IsNullOrWhiteSpace(afterMention) ? commentBody.Trim() : afterMention;
        return true;
    }

    private async Task<bool> TryRecordDeliveryAsync(
        string deliveryId,
        string eventType,
        string repository,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.WebhookDeliveries.Add(new WebhookDelivery
        {
            DeliveryId = deliveryId.Trim(),
            Provider = GitHubIntegrationOptions.ProviderName,
            EventType = eventType,
            Repository = repository,
            ReceivedAt = _timeProvider.GetUtcNow()
        });

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    private async Task UpdateDeliveryTaskIdAsync(string deliveryId, Guid taskId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.WebhookDeliveries
            .Where(w => w.DeliveryId == deliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.TaskId, taskId), ct)
            .ConfigureAwait(false);
    }

    private async Task<Guid?> FindExistingTaskIdAsync(string externalKey, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.AgentTasks
            .AsNoTracking()
            .Where(t => t.ExternalProvider == GitHubIntegrationOptions.ProviderName && t.ExternalKey == externalKey)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    private async Task<(Guid TaskId, bool CreatedNew)> CreateOrResumeTaskAsync(
        string repoCloneUrl,
        string externalKey,
        ExternalTaskRef externalRef,
        ParsedTrigger trigger,
        GitHubIntegrationOptions options,
        CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        var task = new AgentTask
        {
            Id = Guid.NewGuid(),
            Title = trigger.Title,
            Prompt = trigger.Prompt,
            Status = AgentTaskStatus.Pending,
            RepositoryUrl = repoCloneUrl,
            BranchName = trigger.BranchName,
            ProxyProfile = string.IsNullOrWhiteSpace(options.DefaultProxyProfile)
                ? ControlPlaneDatabaseMigrator.DefaultProxyProfileName
                : options.DefaultProxyProfile.Trim(),
            HarnessType = options.DefaultHarnessType,
            HarnessProfileId = options.DefaultHarnessProfileId,
            ExternalProvider = GitHubIntegrationOptions.ProviderName,
            ExternalKey = externalKey,
            ExternalMetadataJson = JsonSerializer.Serialize(externalRef, JsonOptions),
            CreatedAt = now,
            UpdatedAt = now
        };

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.AgentTasks.Add(task);
        db.TaskMessages.Add(new TaskMessage
        {
            Id = Guid.NewGuid(),
            TaskId = task.Id,
            Kind = TaskMessageKind.UserMessage,
            Content = task.Prompt,
            CreatedAt = now
        });

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return (task.Id, true);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Concurrent webhook created the task for this Issue/PR first -> route as follow-up message.
            var existingId = await FindExistingTaskIdAsync(externalKey, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Failed to locate existing task for '{externalKey}' after unique conflict.");
            await messagingService.SendUserMessageAsync(existingId, trigger.Prompt, ct).ConfigureAwait(false);
            return (existingId, false);
        }
    }

    private static string? GetString(JsonElement elem, string name) =>
        elem.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int GetInt(JsonElement elem, string name) =>
        elem.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val)
            ? val
            : 0;

    private static string? GetNestedString(JsonElement root, string objName, string propName) =>
        root.TryGetProperty(objName, out var obj) && obj.ValueKind == JsonValueKind.Object
            ? GetString(obj, propName)
            : null;

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions();
        ProtocolJson.Configure(opts);
        return opts;
    }

    private sealed record ParsedTrigger(
        int IssueNumber,
        bool IsPullRequest,
        string Title,
        string Prompt,
        string BranchName);
}
