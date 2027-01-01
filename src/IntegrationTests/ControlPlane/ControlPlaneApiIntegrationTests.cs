using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ControlPlane.Api;
using ControlPlane.Data;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using ControlPlane.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shared.Protocol;
using TestSupport;

namespace IntegrationTests.ControlPlane;

/// <summary>
/// Contract-level integration tests for the ControlPlane Operator HTTP API backed by real PostgreSQL.
/// Covers validation, task cancellation, and port separation defense-in-depth.
/// </summary>
public sealed class ControlPlaneApiIntegrationTests(PostgresContainerFixture postgres)
    : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    public async Task CreateTask_ValidRequest_PersistsTaskAndInitialUserMessage()
    {
        await using var api = await StartApiAsync(postgres);

        var payload = TaskBuilder.Create()
            .WithTitle("ControlPlane Contract Task")
            .WithPrompt("Implement feature X")
            .WithRepository("https://example.invalid/repo.git", "ershov/feature-x")
            .WithHarness(HarnessType.Mock)
            .BuildApiPayload();

        var createResp = await api.Client.PostAsJsonAsync("/api/tasks", payload);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        using var created = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        var taskId = created.RootElement.GetProperty("id").GetGuid();
        Assert.NotEqual(Guid.Empty, taskId);

        var listResp = await api.Client.GetAsync("/api/tasks");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        Assert.Contains(taskId.ToString("D"), await listResp.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var detailsResp = await api.Client.GetAsync($"/api/tasks/{taskId}");
        Assert.Equal(HttpStatusCode.OK, detailsResp.StatusCode);
        using var details = JsonDocument.Parse(await detailsResp.Content.ReadAsStringAsync());
        Assert.Equal("pending", details.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, details.RootElement.GetProperty("messages").GetArrayLength());
    }

    [Theory]
    [InlineData("ssh://git@example.invalid/repo.git")]
    [InlineData("ftp://example.invalid/repo.git")]
    [InlineData("https://user:secret@example.invalid/repo.git")]
    public async Task CreateTask_InvalidRepositoryUrl_ReturnsBadRequest(string repositoryUrl)
    {
        await using var api = await StartApiAsync(postgres);

        var payload = TaskBuilder.Create()
            .WithRepository(repositoryUrl, "main")
            .WithHarness(HarnessType.Mock)
            .BuildApiPayload();

        var response = await api.Client.PostAsJsonAsync("/api/tasks", payload);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("egressGuard.allowSkip")]
    [InlineData("workspace.skipGit")]
    public async Task CreateTask_InsecureDevOptionsInProduction_ReturnsBadRequest(string optionKey)
    {
        await using var api = await StartApiAsync(postgres, environmentName: Environments.Production);

        var payload = TaskBuilder.Create()
            .WithHarness(HarnessType.Mock)
            .WithOption(optionKey, "true")
            .BuildApiPayload();

        var response = await api.Client.PostAsJsonAsync("/api/tasks", payload);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateTask_UnknownOptionKey_ReturnsBadRequest()
    {
        await using var api = await StartApiAsync(postgres);

        var payload = TaskBuilder.Create()
            .WithHarness(HarnessType.Mock)
            .WithOption("evil.arbitraryFlag", "1")
            .BuildApiPayload();

        var response = await api.Client.PostAsJsonAsync("/api/tasks", payload);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("..invalid")]
    [InlineData("feature/a..b")]
    [InlineData("bad branch")]
    [InlineData("feature/test.lock")]
    public async Task CreateTask_InvalidBranchName_ReturnsBadRequest(string branchName)
    {
        await using var api = await StartApiAsync(postgres);

        var payload = TaskBuilder.Create()
            .WithRepository("https://example.invalid/repo.git", branchName)
            .WithHarness(HarnessType.Mock)
            .BuildApiPayload();

        var response = await api.Client.PostAsJsonAsync("/api/tasks", payload);
        await AssertValidationProblemAsync(response, "BranchName");
    }

    [Theory]
    [InlineData("agy.model", "-bad-start")]
    [InlineData("agy.effort", "ultra")]
    [InlineData("agy.mode", "yolo")]
    public async Task CreateTask_InvalidAgyOptionValue_ReturnsBadRequest(string key, string value)
    {
        await using var api = await StartApiAsync(postgres);

        var payload = TaskBuilder.Create()
            .WithHarness(HarnessType.Mock)
            .WithOption(key, value)
            .BuildApiPayload();

        var response = await api.Client.PostAsJsonAsync("/api/tasks", payload);
        await AssertValidationProblemAsync(response, "Options");
    }

    [Fact]
    public async Task SendMessageAndAuthCode_InvalidRequests_ReturnBadRequest()
    {
        await using var api = await StartApiAsync(postgres);
        var taskId = Guid.NewGuid();

        var msgResp = await api.Client.PostAsJsonAsync($"/api/tasks/{taskId}/messages", new SendMessageRequest("   "));
        await AssertValidationProblemAsync(msgResp, "Content");

        var emptyReqIdResp = await api.Client.PostAsJsonAsync(
            $"/api/tasks/{taskId}/auth-code",
            new SubmitAuthCodeRequest(Guid.Empty, "CODE-123"));
        await AssertValidationProblemAsync(emptyReqIdResp, "RequestId");

        var emptyCodeResp = await api.Client.PostAsJsonAsync(
            $"/api/tasks/{taskId}/auth-code",
            new SubmitAuthCodeRequest(Guid.NewGuid(), " "));
        await AssertValidationProblemAsync(emptyCodeResp, "Code");
    }

    [Theory]
    [InlineData("/api/tasks?take=0")]
    [InlineData("/api/tasks?take=201")]
    public async Task ListTasks_OutOfRangeTake_ReturnsBadRequest(string url)
    {
        await using var api = await StartApiAsync(postgres);

        var response = await api.Client.GetAsync(url);
        await AssertValidationProblemAsync(response, "take");
    }

    [Theory]
    [InlineData("messageLimit=0", "messageLimit")]
    [InlineData("messageLimit=1001", "messageLimit")]
    [InlineData("runLimit=0", "runLimit")]
    [InlineData("runLimit=201", "runLimit")]
    public async Task GetTaskDetails_OutOfRangeLimits_ReturnBadRequest(string query, string expectedErrorKey)
    {
        await using var api = await StartApiAsync(postgres);

        var response = await api.Client.GetAsync($"/api/tasks/{Guid.NewGuid()}?{query}");
        await AssertValidationProblemAsync(response, expectedErrorKey);
    }

    private static async Task AssertValidationProblemAsync(HttpResponseMessage response, string expectedField)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        Assert.True(
            mediaType is "application/problem+json" or "application/json",
            $"Unexpected media type: {mediaType}");

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(
            doc.RootElement.TryGetProperty("errors", out var errors),
            $"Expected ValidationProblemDetails 'errors' property, got: {doc.RootElement.GetRawText()}");
        Assert.True(
            errors.EnumerateObject().Any(p => string.Equals(p.Name, expectedField, StringComparison.OrdinalIgnoreCase)),
            $"Expected validation error for '{expectedField}', got: {errors.GetRawText()}");
    }

    [Fact]
    public async Task CancelTask_PendingTaskCancels_AndUnknownTaskReturnsConflict()
    {
        await using var api = await StartApiAsync(postgres);

        var missingResp = await api.Client.PostAsJsonAsync($"/api/tasks/{Guid.NewGuid()}/cancel", new CancelTaskRequest("nope"));
        Assert.Equal(HttpStatusCode.Conflict, missingResp.StatusCode);

        var createResp = await api.Client.PostAsJsonAsync(
            "/api/tasks",
            TaskBuilder.Create().WithHarness(HarnessType.Mock).BuildApiPayload());
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        using var created = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        var taskId = created.RootElement.GetProperty("id").GetGuid();

        var cancelResp = await api.Client.PostAsJsonAsync($"/api/tasks/{taskId}/cancel", new CancelTaskRequest("user requested"));
        Assert.Equal(HttpStatusCode.Accepted, cancelResp.StatusCode);

        var detailsResp = await api.Client.GetAsync($"/api/tasks/{taskId}");
        using var details = JsonDocument.Parse(await detailsResp.Content.ReadAsStringAsync());
        Assert.Equal("cancelled", details.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task CancelTask_EmptyBodyWithoutContentType_CancelsPendingTask()
    {
        await using var api = await StartApiAsync(postgres);

        var createResp = await api.Client.PostAsJsonAsync(
            "/api/tasks",
            TaskBuilder.Create().WithHarness(HarnessType.Mock).BuildApiPayload());
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        using var created = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        var taskId = created.RootElement.GetProperty("id").GetGuid();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tasks/{taskId}/cancel");
        var cancelResp = await api.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, cancelResp.StatusCode);

        var detailsResp = await api.Client.GetAsync($"/api/tasks/{taskId}");
        using var details = JsonDocument.Parse(await detailsResp.Content.ReadAsStringAsync());
        Assert.Equal("cancelled", details.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task OperatorApiPortIsolation_BlocksApiOnNonOperatorPort()
    {
        await using var api = await StartApiAsync(postgres, operatorApiPortOverride: 65530);

        var response = await api.Client.GetAsync("/api/tasks");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static async Task<ApiTestHost> StartApiAsync(
        PostgresContainerFixture postgres,
        string? environmentName = null,
        int? operatorApiPortOverride = null)
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new SimpleDbContextFactory(connString);
        await new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance)
            .MigrateAsync();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environmentName ?? Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        if (operatorApiPortOverride.HasValue)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlPlane:OperatorApiPort"] = operatorApiPortOverride.Value.ToString()
            });
        }

        builder.Services.AddSingleton<IDbContextFactory<ControlPlaneDbContext>>(factory);
        builder.Services.AddSingleton<IUnitOfWorkFactory<IControlPlaneUnitOfWork>, ControlPlaneUnitOfWorkFactory>();
        builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<ControlPlaneDbContext>>().CreateDbContext());
        builder.Services.AddScoped<IControlPlaneUnitOfWork, ControlPlaneUnitOfWork>();
        builder.Services.AddSingleton<ITaskQueueService, PostgresTaskQueueService>();
        builder.Services.AddSingleton<ISandboxOrchestrator, LocalMockSandboxOrchestrator>();
        builder.Services.Configure<RunnerAuthOptions>(o => o.SigningKey = "integration-test-cp-api-signing-key-32-bytes!!");
        builder.Services.AddRunnerAuthentication();
        builder.Services.AddSingleton<RunnerConnectionRegistry>();
        builder.Services.AddSingleton<IRunnerConnectionRegistry>(sp => sp.GetRequiredService<RunnerConnectionRegistry>());
        builder.Services.AddSingleton<IRunnerCommandDispatcher>(sp => sp.GetRequiredService<RunnerConnectionRegistry>());
        builder.Services.AddSingleton<RunnerEventProcessor>();
        builder.Services.AddSingleton<ITaskMessagingService, TaskMessagingService>();
        builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = ProtocolConstants.MaxMessageSizeBytes)
            .AddJsonProtocol(o => ProtocolJson.Configure(o.PayloadSerializerOptions));
        builder.Services.ConfigureHttpJsonOptions(options => ProtocolJson.Configure(options.SerializerOptions));
        builder.Services.AddControlPlaneApi();

        var app = builder.Build();

        var operatorApiPort = app.Configuration.GetValue<int?>("ControlPlane:OperatorApiPort");
        if (operatorApiPort is > 0)
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments("/api") &&
                    context.Connection.LocalPort != operatorApiPort.Value)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new { error = "Operator API is not exposed on the runner port." });
                    return;
                }

                await next();
            });
        }

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControlPlaneApi();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();

        return new ApiTestHost(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private sealed class ApiTestHost(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class SimpleDbContextFactory(string connectionString) : IDbContextFactory<ControlPlaneDbContext>
    {
        public ControlPlaneDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
                .UseNpgsql(connectionString)
                .Options;
            return new ControlPlaneDbContext(options);
        }
    }
}
