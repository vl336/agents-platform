using System.Net;
using System.Text.Json;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Integrations.GoogleWorkspace;
using ControlPlane.Orchestration;
using ControlPlane.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shared.Protocol;

namespace ControlPlane.Api;

public sealed record CreateTaskRequest(
    string Title,
    string Prompt,
    string RepositoryUrl,
    string BranchName,
    string? ProxyProfile = null,
    HarnessType HarnessType = HarnessType.Mock,
    Guid? HarnessProfileId = null,
    Dictionary<string, string>? Options = null);

public sealed record SendMessageRequest(string Content);

public sealed record SubmitAuthCodeRequest(Guid RequestId, string Code);

public sealed record SubmitUserInputRequest(Guid RequestId, string Answer);

public sealed record CancelTaskRequest(string? Reason = null);

public sealed record UpsertProxyProfileRequest(
    int ProxyPort,
    string? ExpectedExitIp = null,
    string? ExpectedExitCidr = null,
    bool IsEnabled = true,
    string? Description = null);

public sealed record CreateHarnessProfileRequest(
    string Name,
    HarnessType HarnessType = HarnessType.Agy);

public sealed record ResetHarnessProfileAuthRequest(
    bool ClearSession = false);

public static class TaskEndpoints
{
    private const int MaxOptionsCount = 20;
    private const int MaxOptionKeyLength = 64;
    private const int MaxOptionValueLength = 256;

    private static readonly HashSet<string> AllowedOptionKeys = new(
        [
            "mock.targetFile",
            "mock.steps",
            "mock.stepDelayMs",
            "mock.waitForUserMessages",
            "mock.requireAuth",
            "mock.authUrl",
            "mock.expectedAuthCode",
            "mock.authTimeoutSeconds",
            "mock.fail",
            "agy.model",
            "agy.effort",
            "agy.mode",
            "google.docs.enabled",
            "google.docs.documentId"
        ],
        StringComparer.Ordinal);

    private static readonly HashSet<string> AllowedAgyEfforts = new(
        ["none", "low", "medium", "high", "xhigh", "max"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedAgyModes = new(
        ["accept-edits", "auto", "plan"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> InsecureDevOnlyOptionKeys = new(
        [
            "egressGuard.allowSkip",
            "workspace.skipGit"
        ],
        StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public static IEndpointRouteBuilder MapControlPlaneApi(this IEndpointRouteBuilder app)
    {
        var tasks = app.MapGroup("/api/tasks");

        tasks.MapPost("/", CreateTaskAsync);
        tasks.MapGet("/", ListTasksAsync);
        tasks.MapGet("/{taskId:guid}", GetTaskDetailsAsync);
        tasks.MapPost("/{taskId:guid}/messages", SendMessageAsync);
        tasks.MapPost("/{taskId:guid}/auth-code", SubmitAuthCodeAsync);
        tasks.MapPost("/{taskId:guid}/user-input", SubmitUserInputAsync);
        tasks.MapPost("/{taskId:guid}/cancel", CancelTaskAsync);

        var profiles = app.MapGroup("/api/proxy-profiles");
        profiles.MapGet("/", ListProxyProfilesAsync);
        profiles.MapPut("/{name}", UpsertProxyProfileAsync);

        var harnessProfiles = app.MapGroup("/api/harness-profiles");
        harnessProfiles.MapGet("/", ListHarnessProfilesAsync);
        harnessProfiles.MapPost("/", CreateHarnessProfileAsync);
        harnessProfiles.MapPost("/{profileId:guid}/reset-auth", ResetHarnessProfileAuthAsync);

        return app;
    }

    private static async Task<IResult> CreateTaskAsync(
        CreateTaskRequest request,
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        IHostEnvironment environment,
        IConfiguration configuration,
        IServiceProvider services,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Title) ||
            string.IsNullOrWhiteSpace(request.Prompt) ||
            string.IsNullOrWhiteSpace(request.RepositoryUrl) ||
            string.IsNullOrWhiteSpace(request.BranchName))
        {
            return Results.BadRequest(new { error = "Title, Prompt, RepositoryUrl, and BranchName are required." });
        }

        var title = request.Title.Trim();
        var repoUrl = request.RepositoryUrl.Trim();
        var branchName = request.BranchName.Trim();

        if (title.Length > 200)
        {
            return Results.BadRequest(new { error = "Title must not exceed 200 characters." });
        }

        if (repoUrl.Length > 500)
        {
            return Results.BadRequest(new { error = "RepositoryUrl must not exceed 500 characters." });
        }

        if (branchName.Length > 200 || !IsValidBranchName(branchName))
        {
            return Results.BadRequest(new { error = $"BranchName '{branchName}' is not a valid git branch name." });
        }

        if (!Uri.TryCreate(repoUrl, UriKind.Absolute, out var repoUri) ||
            (repoUri.Scheme != Uri.UriSchemeHttp && repoUri.Scheme != Uri.UriSchemeHttps))
        {
            return Results.BadRequest(new { error = "RepositoryUrl must be an absolute http:// or https:// URL." });
        }

        if (!string.IsNullOrEmpty(repoUri.UserInfo))
        {
            return Results.BadRequest(new { error = "RepositoryUrl must not contain embedded credentials." });
        }

        if (!Enum.IsDefined(request.HarnessType))
        {
            return Results.BadRequest(new { error = $"Unsupported HarnessType '{request.HarnessType}'." });
        }

        var allowInsecureOptions = environment.IsDevelopment() ||
            configuration.GetValue("Sandbox:AllowInsecureOptions", defaultValue: false);

        if (!TryValidateOptions(request.Options, allowInsecureOptions, out var optionsError))
        {
            return Results.BadRequest(new { error = optionsError });
        }

        var googleWorkspaceTokenService = services.GetService<IGoogleWorkspaceTokenService>();
        if (IsGoogleDocsRequested(request.Options) &&
            (googleWorkspaceTokenService is null || !googleWorkspaceTokenService.IsConfigured))
        {
            return Results.BadRequest(new { error = "Google Workspace integration is not configured in ControlPlane." });
        }

        var proxyProfileName = string.IsNullOrWhiteSpace(request.ProxyProfile)
            ? ControlPlaneDatabaseMigrator.DefaultProxyProfileName
            : request.ProxyProfile.Trim();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var profile = await db.ProxyProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Name == proxyProfileName, ct);
        if (profile is null)
        {
            return Results.BadRequest(new { error = $"ProxyProfile '{proxyProfileName}' does not exist." });
        }

        if (!profile.IsEnabled)
        {
            return Results.BadRequest(new { error = $"ProxyProfile '{proxyProfileName}' is disabled." });
        }

        if (request.HarnessProfileId.HasValue)
        {
            var harnessProfile = await db.HarnessAccountProfiles
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == request.HarnessProfileId.Value, ct);
            if (harnessProfile is null)
            {
                return Results.BadRequest(new { error = $"HarnessProfileId '{request.HarnessProfileId}' does not exist." });
            }

            if (harnessProfile.HarnessType != request.HarnessType)
            {
                return Results.BadRequest(new
                {
                    error = $"HarnessProfileId '{request.HarnessProfileId}' has HarnessType '{harnessProfile.HarnessType}', which does not match task HarnessType '{request.HarnessType}'."
                });
            }
        }

        var now = DateTimeOffset.UtcNow;
        var task = new AgentTask
        {
            Id = Guid.NewGuid(),
            Title = title,
            Prompt = request.Prompt,
            Status = AgentTaskStatus.Pending,
            RepositoryUrl = repoUrl,
            BranchName = branchName,
            ProxyProfile = proxyProfileName,
            HarnessType = request.HarnessType,
            HarnessProfileId = request.HarnessProfileId,
            OptionsJson = request.Options is { Count: > 0 }
                ? JsonSerializer.Serialize(request.Options, JsonOptions)
                : null,
            CreatedAt = now,
            UpdatedAt = now
        };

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
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            return Results.BadRequest(new { error = "Referenced ProxyProfile or HarnessProfileId is invalid." });
        }

        return Results.Created($"/api/tasks/{task.Id}", new
        {
            task.Id,
            task.Title,
            task.Status,
            task.RepositoryUrl,
            task.BranchName,
            task.ProxyProfile,
            task.HarnessType,
            task.PvcName,
            task.CreatedAt
        });
    }

    private static async Task<IResult> ListTasksAsync(
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        int take = 50,
        CancellationToken ct = default)
    {
        var boundedTake = Math.Clamp(take, 1, 200);
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var items = await db.AgentTasks
            .AsNoTracking()
            .OrderByDescending(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .Take(boundedTake)
            .Select(t => new
            {
                t.Id,
                t.Title,
                t.Status,
                t.RepositoryUrl,
                t.BranchName,
                t.ProxyProfile,
                t.HarnessType,
                t.PvcName,
                t.CreatedAt,
                t.UpdatedAt
            })
            .ToListAsync(ct);

        return Results.Ok(items);
    }

    private static async Task<IResult> GetTaskDetailsAsync(
        Guid taskId,
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        int messageLimit = 200,
        int runLimit = 50,
        bool includeLogs = true,
        CancellationToken ct = default)
    {
        var boundedMessageLimit = Math.Clamp(messageLimit, 1, 1000);
        var boundedRunLimit = Math.Clamp(runLimit, 1, 200);

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var task = await db.AgentTasks
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);

        if (task is null)
        {
            return Results.NotFound(new { error = $"Task '{taskId}' not found." });
        }

        var runs = await db.TaskRuns
            .AsNoTracking()
            .Where(r => r.TaskId == taskId)
            .OrderByDescending(r => r.StartedAt)
            .Take(boundedRunLimit)
            .Select(r => new
            {
                r.Id,
                r.PodName,
                r.PvcName,
                r.ProxyProfile,
                r.HarnessType,
                r.Status,
                r.Outcome,
                r.LastSequence,
                r.Summary,
                r.ErrorCode,
                r.ErrorMessage,
                r.StartedAt,
                r.CompletedAt,
                r.LastHeartbeatAt
            })
            .ToListAsync(ct);

        runs.Reverse();

        var messageQuery = db.TaskMessages
            .AsNoTracking()
            .Where(m => m.TaskId == taskId);

        if (!includeLogs)
        {
            messageQuery = messageQuery.Where(m => m.Kind != TaskMessageKind.Log);
        }

        var messages = await messageQuery
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Sequence)
            .ThenByDescending(m => m.Id)
            .Take(boundedMessageLimit)
            .Select(m => new
            {
                m.Id,
                m.RunId,
                m.Kind,
                m.Sequence,
                m.Content,
                m.MetadataJson,
                m.CreatedAt
            })
            .ToListAsync(ct);

        messages.Reverse();

        return Results.Ok(new
        {
            task.Id,
            task.Title,
            task.Prompt,
            task.Status,
            task.RepositoryUrl,
            task.BranchName,
            task.ProxyProfile,
            task.HarnessType,
            task.PvcName,
            task.CreatedAt,
            task.UpdatedAt,
            Runs = runs,
            Messages = messages
        });
    }

    private static async Task<IResult> SendMessageAsync(
        Guid taskId,
        SendMessageRequest request,
        ITaskMessagingService messaging,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Content))
        {
            return Results.BadRequest(new { error = "Content is required." });
        }

        try
        {
            var result = await messaging.SendUserMessageAsync(taskId, request.Content, ct);
            return Results.Ok(result);
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound(new { error = $"Task '{taskId}' not found." });
        }
    }

    private static async Task<IResult> SubmitAuthCodeAsync(
        Guid taskId,
        SubmitAuthCodeRequest request,
        ITaskMessagingService messaging,
        CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Code))
        {
            return Results.BadRequest(new { error = "RequestId and Code are required." });
        }

        var accepted = await messaging.SubmitAuthCodeAsync(taskId, request.RequestId, request.Code, ct);
        return accepted
            ? Results.Accepted()
            : Results.Conflict(new { error = "Task has no active run waiting for authorization." });
    }

    private static async Task<IResult> SubmitUserInputAsync(
        Guid taskId,
        SubmitUserInputRequest request,
        ITaskMessagingService messaging,
        CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Answer))
        {
            return Results.BadRequest(new { error = "RequestId and Answer are required." });
        }

        var accepted = await messaging.SubmitUserInputResponseAsync(taskId, request.RequestId, request.Answer, ct);
        return accepted
            ? Results.Accepted()
            : Results.Conflict(new { error = "Task has no active run waiting for user input." });
    }

    private static async Task<IResult> CancelTaskAsync(
        Guid taskId,
        CancelTaskRequest? request,
        ITaskMessagingService messaging,
        CancellationToken ct)
    {
        var cancelled = await messaging.CancelTaskAsync(taskId, request?.Reason ?? "Cancelled via API.", ct);
        return cancelled
            ? Results.Accepted()
            : Results.Conflict(new { error = "Task not found or already terminal." });
    }

    private static async Task<IResult> ListProxyProfilesAsync(
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var items = await db.ProxyProfiles
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .ToListAsync(ct);
        return Results.Ok(items);
    }

    private static async Task<IResult> UpsertProxyProfileAsync(
        string name,
        UpsertProxyProfileRequest request,
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        CancellationToken ct)
    {
        var trimmedName = name?.Trim() ?? string.Empty;
        try
        {
            SandboxResourceNames.ValidateDnsLabel(trimmedName, nameof(name));
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }

        if (request.ProxyPort is < 1 or > 65535)
        {
            return Results.BadRequest(new { error = "ProxyPort must be between 1 and 65535." });
        }

        var expectedIp = string.IsNullOrWhiteSpace(request.ExpectedExitIp) ? null : request.ExpectedExitIp.Trim();
        var expectedCidr = string.IsNullOrWhiteSpace(request.ExpectedExitCidr) ? null : request.ExpectedExitCidr.Trim();
        var description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();

        if (expectedIp is not null && (expectedIp.Length > 64 || !IPAddress.TryParse(expectedIp, out _)))
        {
            return Results.BadRequest(new { error = $"ExpectedExitIp '{expectedIp}' is not a valid IP address." });
        }

        if (expectedCidr is not null && (expectedCidr.Length > 64 || !IPNetwork.TryParse(expectedCidr, out _)))
        {
            return Results.BadRequest(new { error = $"ExpectedExitCidr '{expectedCidr}' is not a valid CIDR network." });
        }

        if (description is not null && description.Length > 500)
        {
            return Results.BadRequest(new { error = "Description must not exceed 500 characters." });
        }

        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.ProxyProfiles.FirstOrDefaultAsync(p => p.Name == trimmedName, ct);
        if (existing is null)
        {
            existing = new ProxyProfileEntity
            {
                Name = trimmedName,
                ProxyPort = request.ProxyPort,
                ExpectedExitIp = expectedIp,
                ExpectedExitCidr = expectedCidr,
                IsEnabled = request.IsEnabled,
                Description = description,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.ProxyProfiles.Add(existing);
        }
        else
        {
            existing.ProxyPort = request.ProxyPort;
            existing.ExpectedExitIp = expectedIp;
            existing.ExpectedExitCidr = expectedCidr;
            existing.IsEnabled = request.IsEnabled;
            existing.Description = description;
            existing.UpdatedAt = now;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Results.Conflict(new { error = $"ProxyPort {request.ProxyPort} or profile '{trimmedName}' conflicts with an existing profile." });
        }

        return Results.Ok(existing);
    }

    private static async Task<IResult> ListHarnessProfilesAsync(
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var items = await db.HarnessAccountProfiles
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.HarnessType,
                p.Status,
                p.CooldownUntil,
                p.StatusReason,
                HasSessionState = p.SessionStateEncrypted != null && p.SessionStateEncrypted != "",
                p.CreatedAt,
                p.UpdatedAt
            })
            .ToListAsync(ct);

        return Results.Ok(items);
    }

    private static async Task<IResult> CreateHarnessProfileAsync(
        CreateHarnessProfileRequest request,
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        CancellationToken ct)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100)
        {
            return Results.BadRequest(new { error = "Name is required and must not exceed 100 characters." });
        }

        if (!Enum.IsDefined(request.HarnessType))
        {
            return Results.BadRequest(new { error = $"Unsupported HarnessType '{request.HarnessType}'." });
        }

        var now = DateTimeOffset.UtcNow;
        var profile = new HarnessAccountProfile
        {
            Id = Guid.NewGuid(),
            Name = name,
            HarnessType = request.HarnessType,
            Status = HarnessAccountStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.HarnessAccountProfiles.Add(profile);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Results.Conflict(new { error = $"Harness profile '{name}' already exists." });
        }

        return Results.Created($"/api/harness-profiles/{profile.Id}", new
        {
            profile.Id,
            profile.Name,
            profile.HarnessType,
            profile.Status,
            HasSessionState = false,
            profile.CreatedAt,
            profile.UpdatedAt
        });
    }

    private static async Task<IResult> ResetHarnessProfileAuthAsync(
        Guid profileId,
        ResetHarnessProfileAuthRequest? request,
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var profile = await db.HarnessAccountProfiles.FirstOrDefaultAsync(p => p.Id == profileId, ct);
        if (profile is null)
        {
            return Results.NotFound(new { error = $"Harness profile '{profileId}' not found." });
        }

        profile.Status = HarnessAccountStatus.Active;
        profile.StatusReason = null;
        profile.CooldownUntil = null;
        if (request?.ClearSession == true)
        {
            profile.SessionStateEncrypted = null;
        }

        profile.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            profile.Id,
            profile.Name,
            profile.HarnessType,
            profile.Status,
            HasSessionState = !string.IsNullOrWhiteSpace(profile.SessionStateEncrypted),
            profile.UpdatedAt
        });
    }

    private static bool TryValidateOptions(
        Dictionary<string, string>? options,
        bool allowInsecureOptions,
        out string? error)
    {
        error = null;
        if (options is null || options.Count == 0)
        {
            return true;
        }

        if (options.Count > MaxOptionsCount)
        {
            error = $"Options cannot contain more than {MaxOptionsCount} entries.";
            return false;
        }

        foreach (var (key, value) in options)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > MaxOptionKeyLength)
            {
                error = $"Option key '{key}' is invalid or too long.";
                return false;
            }

            if (value is not null && value.Length > MaxOptionValueLength)
            {
                error = $"Option value for '{key}' exceeds {MaxOptionValueLength} characters.";
                return false;
            }

            if (AllowedOptionKeys.Contains(key))
            {
                if (!TryValidateAllowedOptionValue(key, value, out error))
                {
                    return false;
                }

                continue;
            }

            if (InsecureDevOnlyOptionKeys.Contains(key))
            {
                if (!allowInsecureOptions)
                {
                    error = $"Option '{key}' is disabled outside Development unless Sandbox:AllowInsecureOptions=true.";
                    return false;
                }

                continue;
            }

            error = $"Option key '{key}' is not allowed.";
            return false;
        }

        return true;
    }

    private static bool IsGoogleDocsRequested(Dictionary<string, string>? options)
    {
        if (options is null || options.Count == 0)
        {
            return false;
        }

        if (options.TryGetValue("google.docs.enabled", out var enabledVal))
        {
            if (string.Equals(enabledVal?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.Equals(enabledVal?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return options.TryGetValue("google.docs.documentId", out var docId) &&
               !string.IsNullOrWhiteSpace(docId);
    }

    private static bool TryValidateAllowedOptionValue(string key, string? value, out string? error)
    {
        error = null;
        var trimmed = value?.Trim() ?? string.Empty;

        switch (key)
        {
            case "agy.model":
                if (trimmed.Length == 0 || trimmed.Length > 128 || !char.IsAsciiLetterOrDigit(trimmed[0]) ||
                    trimmed.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '/' or '-')))
                {
                    error = "Option 'agy.model' must start with an alphanumeric character and contain only [a-zA-Z0-9._:/-].";
                    return false;
                }

                return true;

            case "agy.effort":
                if (!AllowedAgyEfforts.Contains(trimmed))
                {
                    error = "Option 'agy.effort' must be one of: none, low, medium, high, xhigh, max.";
                    return false;
                }

                return true;

            case "agy.mode":
                if (!AllowedAgyModes.Contains(trimmed))
                {
                    error = "Option 'agy.mode' must be one of: accept-edits, auto, plan.";
                    return false;
                }

                return true;

            case "google.docs.enabled":
                if (!string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Option 'google.docs.enabled' must be 'true' or 'false'.";
                    return false;
                }

                return true;

            case "google.docs.documentId":
                if (trimmed.Length < 4 || trimmed.Length > 128 ||
                    trimmed.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
                {
                    error = "Option 'google.docs.documentId' must be 4-128 chars of [a-zA-Z0-9_-].";
                    return false;
                }

                return true;

            default:
                return true;
        }
    }

    private static bool IsValidBranchName(string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName) ||
            branchName == "@" ||
            branchName.StartsWith('-') ||
            branchName.StartsWith('/') ||
            branchName.EndsWith('/') ||
            branchName.EndsWith('.') ||
            branchName.Contains("..", StringComparison.Ordinal) ||
            branchName.Contains("//", StringComparison.Ordinal) ||
            branchName.Contains("@{", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in branchName)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            {
                return false;
            }
        }

        foreach (var segment in branchName.Split('/'))
        {
            if (segment.Length == 0 ||
                segment.StartsWith('.') ||
                segment.EndsWith(".lock", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions();
        ProtocolJson.Configure(opts);
        return opts;
    }
}
