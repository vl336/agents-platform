using System.Text.Json;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Services;
using Microsoft.EntityFrameworkCore;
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

public static class TaskEndpoints
{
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

        return app;
    }

    private static async Task<IResult> CreateTaskAsync(
        CreateTaskRequest request,
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Title) ||
            string.IsNullOrWhiteSpace(request.Prompt) ||
            string.IsNullOrWhiteSpace(request.RepositoryUrl) ||
            string.IsNullOrWhiteSpace(request.BranchName))
        {
            return Results.BadRequest(new { error = "Title, Prompt, RepositoryUrl, and BranchName are required." });
        }

        if (!Uri.TryCreate(request.RepositoryUrl.Trim(), UriKind.Absolute, out var repoUri) ||
            (repoUri.Scheme != Uri.UriSchemeHttp && repoUri.Scheme != Uri.UriSchemeHttps))
        {
            return Results.BadRequest(new { error = "RepositoryUrl must be an absolute http:// or https:// URL." });
        }

        var proxyProfileName = string.IsNullOrWhiteSpace(request.ProxyProfile)
            ? ControlPlaneDatabaseMigrator.DefaultProxyProfileName
            : request.ProxyProfile.Trim();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var profileExists = await db.ProxyProfiles
            .AsNoTracking()
            .AnyAsync(p => p.Name == proxyProfileName, ct);
        if (!profileExists)
        {
            return Results.BadRequest(new { error = $"ProxyProfile '{proxyProfileName}' does not exist." });
        }

        if (request.HarnessProfileId.HasValue)
        {
            var harnessProfileExists = await db.HarnessAccountProfiles
                .AsNoTracking()
                .AnyAsync(p => p.Id == request.HarnessProfileId.Value, ct);
            if (!harnessProfileExists)
            {
                return Results.BadRequest(new { error = $"HarnessProfileId '{request.HarnessProfileId}' does not exist." });
            }
        }

        var now = DateTimeOffset.UtcNow;
        var task = new AgentTask
        {
            Id = Guid.NewGuid(),
            Title = request.Title.Trim(),
            Prompt = request.Prompt,
            Status = AgentTaskStatus.Pending,
            RepositoryUrl = request.RepositoryUrl.Trim(),
            BranchName = request.BranchName.Trim(),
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

        await db.SaveChangesAsync(ct);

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
        CancellationToken ct)
    {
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
            .OrderBy(r => r.StartedAt)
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

        var messages = await db.TaskMessages
            .AsNoTracking()
            .Where(m => m.TaskId == taskId)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Sequence)
            .ThenBy(m => m.Id)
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
        if (string.IsNullOrWhiteSpace(name) || request.ProxyPort is < 1 or > 65535)
        {
            return Results.BadRequest(new { error = "Valid profile name and ProxyPort (1-65535) are required." });
        }

        var trimmedName = name.Trim();
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.ProxyProfiles.FirstOrDefaultAsync(p => p.Name == trimmedName, ct);
        if (existing is null)
        {
            existing = new ProxyProfileEntity
            {
                Name = trimmedName,
                ProxyPort = request.ProxyPort,
                ExpectedExitIp = request.ExpectedExitIp,
                ExpectedExitCidr = request.ExpectedExitCidr,
                IsEnabled = request.IsEnabled,
                Description = request.Description,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.ProxyProfiles.Add(existing);
        }
        else
        {
            existing.ProxyPort = request.ProxyPort;
            existing.ExpectedExitIp = request.ExpectedExitIp;
            existing.ExpectedExitCidr = request.ExpectedExitCidr;
            existing.IsEnabled = request.IsEnabled;
            existing.Description = request.Description;
            existing.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok(existing);
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions();
        ProtocolJson.Configure(opts);
        return opts;
    }
}
