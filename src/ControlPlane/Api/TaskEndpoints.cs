using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using ControlPlane.Api.Validation;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shared.Protocol;

namespace ControlPlane.Api;

public static class TaskEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public static IServiceCollection AddControlPlaneApi(this IServiceCollection services)
    {
        services.AddValidation();
        return services;
    }

    public static IEndpointRouteBuilder MapControlPlaneApi(this IEndpointRouteBuilder app)
    {
        var tasks = app.MapGroup("/api/tasks");

        tasks.MapPost("/", CreateTaskAsync);
        tasks.MapGet("/", ListTasksAsync);
        tasks.MapGet("/{taskId:guid}", GetTaskDetailsAsync);
        tasks.MapPost("/{taskId:guid}/messages", SendMessageAsync);
        tasks.MapPost("/{taskId:guid}/auth-code", SubmitAuthCodeAsync);
        tasks.MapPost("/{taskId:guid}/cancel", CancelTaskAsync);
        tasks.MapDelete("/{taskId:guid}/pod", StopTaskPodAsync);

        var profiles = app.MapGroup("/api/proxy-profiles");
        profiles.MapGet("/", ListProxyProfilesAsync);
        profiles.MapPut("/{name}", UpsertProxyProfileAsync);

        return app;
    }

    private static async Task<IResult> CreateTaskAsync(
        CreateTaskRequest request,
        IControlPlaneUnitOfWork uow,
        CancellationToken ct)
    {
        var title = request.Title.Trim();
        var repoUrl = request.RepositoryUrl.Trim();
        var branchName = request.BranchName.Trim();
        var proxyProfileName = string.IsNullOrWhiteSpace(request.ProxyProfile)
            ? ControlPlaneDatabaseMigrator.DefaultProxyProfileName
            : request.ProxyProfile.Trim();

        var profile = await uow.ProxyProfiles.GetByNameReadOnlyAsync(proxyProfileName, ct);
        if (profile is null)
        {
            return Results.BadRequest(new { error = $"ProxyProfile '{proxyProfileName}' does not exist." });
        }

        if (!profile.IsEnabled)
        {
            return Results.BadRequest(new { error = $"ProxyProfile '{proxyProfileName}' is disabled." });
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
            OptionsJson = request.Options is { Count: > 0 }
                ? JsonSerializer.Serialize(
                    request.Options.ToDictionary(
                        kv => kv.Key,
                        kv => kv.Key.StartsWith("agy.", StringComparison.Ordinal) && kv.Value is not null
                            ? kv.Value.Trim()
                            : kv.Value,
                        StringComparer.Ordinal),
                    JsonOptions)
                : null,
            CreatedAt = now,
            UpdatedAt = now
        };

        uow.AgentTasks.Add(task);
        uow.TaskMessages.Add(new TaskMessage
        {
            Id = Guid.NewGuid(),
            TaskId = task.Id,
            Kind = TaskMessageKind.UserMessage,
            Content = task.Prompt,
            CreatedAt = now
        });

        try
        {
            await uow.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            return Results.BadRequest(new { error = "Referenced ProxyProfile is invalid." });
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
        IControlPlaneUnitOfWork uow,
        [Range(1, 200)] int take = 50,
        CancellationToken ct = default)
    {
        var items = await uow.AgentTasks.GetRecentSummariesAsync(take, ct);
        return Results.Ok(items);
    }

    private static async Task<IResult> GetTaskDetailsAsync(
        Guid taskId,
        IControlPlaneUnitOfWork uow,
        [Range(1, 1000)] int messageLimit = 200,
        [Range(1, 200)] int runLimit = 50,
        bool includeLogs = true,
        CancellationToken ct = default)
    {
        var task = await uow.AgentTasks.GetByIdReadOnlyAsync(taskId, ct);
        if (task is null)
        {
            return Results.NotFound(new { error = $"Task '{taskId}' not found." });
        }

        var runEntities = await uow.TaskRuns.GetRecentByTaskIdAsync(taskId, runLimit, ct);
        var runs = runEntities.Select(r => new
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
        }).ToList();

        var messageEntities = await uow.TaskMessages.GetRecentByTaskIdAsync(
            taskId,
            messageLimit,
            includeLogs,
            ct);
        var messages = messageEntities.Select(m => new
        {
            m.Id,
            m.RunId,
            m.Kind,
            m.Sequence,
            m.Content,
            m.MetadataJson,
            m.CreatedAt
        }).ToList();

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
        var accepted = await messaging.SubmitAuthCodeAsync(taskId, request.RequestId, request.Code, ct);
        return accepted
            ? Results.Accepted()
            : Results.Conflict(new { error = "Task has no active run waiting for authorization." });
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

    private static async Task<IResult> StopTaskPodAsync(
        Guid taskId,
        ITaskMessagingService messaging,
        CancellationToken ct)
    {
        var stopped = await messaging.CancelTaskAsync(taskId, "Pod stopped manually via API.", ct);
        return stopped
            ? Results.Accepted(value: new { message = "Pod stop requested; PVC is preserved." })
            : Results.Conflict(new { error = "Task has no active pod to stop." });
    }

    private static async Task<IResult> ListProxyProfilesAsync(
        IControlPlaneUnitOfWork uow,
        CancellationToken ct)
    {
        var items = await uow.ProxyProfiles.GetAllAsync(ct);
        return Results.Ok(items);
    }

    private static async Task<IResult> UpsertProxyProfileAsync(
        [DnsLabel] string name,
        UpsertProxyProfileRequest request,
        IControlPlaneUnitOfWork uow,
        CancellationToken ct)
    {
        var trimmedName = name.Trim();
        var expectedIp = string.IsNullOrWhiteSpace(request.ExpectedExitIp) ? null : request.ExpectedExitIp.Trim();
        var expectedCidr = string.IsNullOrWhiteSpace(request.ExpectedExitCidr) ? null : request.ExpectedExitCidr.Trim();
        var description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();

        var now = DateTimeOffset.UtcNow;

        var existing = await uow.ProxyProfiles.GetByNameAsync(trimmedName, ct);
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
            uow.ProxyProfiles.Add(existing);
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
            await uow.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Results.Conflict(new { error = $"ProxyPort {request.ProxyPort} or profile '{trimmedName}' conflicts with an existing profile." });
        }

        return Results.Ok(existing);
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions();
        ProtocolJson.Configure(opts);
        return opts;
    }
}
