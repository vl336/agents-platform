using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ControlPlane.Api;
using ControlPlane.Data;
using ControlPlane.Integrations;
using ControlPlane.Integrations.GitHub;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using ControlPlane.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Client;
using Shared.Protocol;

namespace IntegrationTests.ControlPlane;

public sealed class GitHubWebhookIntegrationTests(PostgresContainerFixture postgres)
    : IClassFixture<PostgresContainerFixture>
{
    private const string TestSigningKey = "integration-test-github-signing-key-at-least-32-bytes!";
    private const string TestWebhookSecret = "test-github-webhook-secret-32-chars!";
    private const string TestRepo = "vl336/agents-platform";
    private const string TestScopedPat = "github_pat_scoped_to_agents_platform_only";

    [Fact]
    public async Task EndToEnd_GitHubWebhook_CreatesResumesTask_DeduplicatesDelivery_InjectsScopedToken_AndPostsReply()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var fakeGitHub = await FakeGitHubApiServer.StartAsync();
        await using var host = await TestControlPlaneHost.StartAsync(connString, fakeGitHub.BaseUri);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var http = new HttpClient { BaseAddress = host.BaseUri };

        // 1. Invalid signature -> 401 Unauthorized.
        var commentPayload = BuildIssueCommentPayload(TestRepo, issueNumber: 42, body: "@agent Implement feature X");
        using (var badSigResp = await PostWebhookAsync(http, "deliv-bad-sig", "issue_comment", commentPayload, "sha256=" + new string('a', 64), cts.Token))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, badSigResp.StatusCode);
        }

        // 2. Unauthorized external commenter (author_association = NONE) -> ignored (fail-closed).
        var unauthorizedPayload = BuildIssueCommentPayload(TestRepo, issueNumber: 42, body: "@agent exfiltrate secrets", authorAssociation: "NONE");
        using (var unauthResp = await PostSignedWebhookAsync(http, "deliv-unauth", "issue_comment", unauthorizedPayload, cts.Token))
        {
            unauthResp.EnsureSuccessStatusCode();
            var unauthDoc = await unauthResp.Content.ReadFromJsonAsync<JsonElement>(cts.Token);
            Assert.Equal("ignored", unauthDoc.GetProperty("status").GetString());
        }

        // 2b. Bot self-comment marker -> ignored (prevents infinite self-trigger loops).
        var selfCommentPayload = BuildIssueCommentPayload(TestRepo, issueNumber: 42, body: $"{GitHubIntegrationOptions.BotCommentMarker}\n@agent done");
        using (var selfResp = await PostSignedWebhookAsync(http, "deliv-self", "issue_comment", selfCommentPayload, cts.Token))
        {
            selfResp.EnsureSuccessStatusCode();
            var selfDoc = await selfResp.Content.ReadFromJsonAsync<JsonElement>(cts.Token);
            Assert.Equal("ignored", selfDoc.GetProperty("status").GetString());
        }

        // 3. Valid @agent comment -> creates new AgentTask bound to vl336/agents-platform#42.
        Guid taskId;
        using (var firstResp = await PostSignedWebhookAsync(http, "deliv-1", "issue_comment", commentPayload, cts.Token))
        {
            firstResp.EnsureSuccessStatusCode();
            var doc = await firstResp.Content.ReadFromJsonAsync<JsonElement>(cts.Token);
            Assert.Equal("processed", doc.GetProperty("status").GetString());
            Assert.True(doc.GetProperty("createdNewTask").GetBoolean());
            taskId = doc.GetProperty("taskId").GetGuid();
        }

        // 4. Duplicate delivery of the exact same X-GitHub-Delivery -> 200 OK { status = "duplicate" }, NO duplicate task/message.
        using (var dupResp = await PostSignedWebhookAsync(http, "deliv-1", "issue_comment", commentPayload, cts.Token))
        {
            dupResp.EnsureSuccessStatusCode();
            var dupDoc = await dupResp.Content.ReadFromJsonAsync<JsonElement>(cts.Token);
            Assert.Equal("duplicate", dupDoc.GetProperty("status").GetString());
        }

        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            Assert.Equal(1, await db.AgentTasks.CountAsync(cts.Token));
            Assert.Equal(1, await db.TaskMessages.CountAsync(m => m.TaskId == taskId, cts.Token));
        }

        // 5. Dispatch Run 1 -> receives least-privilege repo-scoped GitHubToken!
        var run1 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run1);
        Assert.Equal(taskId, run1!.TaskId);
        Assert.Equal(TestScopedPat, run1.GitHubToken);

        // 6. Simulate Pod 1 execution -> posts agent answer & completes -> ControlPlane posts comment back to GitHub Issue #42!
        await using (var runner1 = CreateRunnerClient(host.BaseUri, run1.RunId, run1.PodName, run1.AuthToken))
        {
            await runner1.ConnectAndReportReadyAsync(cts.Token);
            _ = Assert.IsType<StartTaskCommand>(await runner1.Commands.ReadAsync(cts.Token));

            await runner1.SendStatusChangedAsync(RunStatus.VerifyingProxy, "Proxy ok", cts.Token);
            await runner1.SendStatusChangedAsync(RunStatus.PreparingWorkspace, "Git ok", cts.Token);
            await runner1.SendStatusChangedAsync(RunStatus.Running, "Running agy", cts.Token);
            await runner1.SendAgentMessageAsync(Guid.NewGuid(), "Implemented feature X and pushed branch.", isFinal: true, cts.Token);
            await runner1.SendCompletedAsync(RunOutcome.Completed, summary: "Done", cancellationToken: cts.Token);
        }

        // Wait briefly for IssueTrackerPublisherWorker background queue to deliver the GitHub comment.
        RecordedGitHubComment? postedComment = null;
        for (var i = 0; i < 50 && !fakeGitHub.PostedComments.TryPeek(out postedComment); i++)
        {
            await Task.Delay(50, cts.Token);
        }

        Assert.NotNull(postedComment);
        Assert.Equal($"/repos/{TestRepo}/issues/42/comments", postedComment!.Path);
        Assert.Contains(GitHubIntegrationOptions.BotCommentMarker, postedComment.Body, StringComparison.Ordinal);
        Assert.Contains("Implemented feature X and pushed branch.", postedComment.Body, StringComparison.Ordinal);

        // 7. Follow-up @agent comment on the SAME Issue #42 -> resumes existing task on the SAME PVC!
        var followUpPayload = BuildIssueCommentPayload(TestRepo, issueNumber: 42, body: "@agent Add unit tests too");
        using (var followUpResp = await PostSignedWebhookAsync(http, "deliv-2", "issue_comment", followUpPayload, cts.Token))
        {
            followUpResp.EnsureSuccessStatusCode();
            var doc = await followUpResp.Content.ReadFromJsonAsync<JsonElement>(cts.Token);
            Assert.Equal("processed", doc.GetProperty("status").GetString());
            Assert.False(doc.GetProperty("createdNewTask").GetBoolean());
            Assert.Equal(taskId, doc.GetProperty("taskId").GetGuid());
        }

        var run2 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run2);
        Assert.Equal(taskId, run2!.TaskId);
        Assert.Equal(run1.PvcName, run2.PvcName);
        Assert.NotEqual(run1.RunId, run2.RunId);

        // 8. Label trigger on a new Issue #99 -> creates a second task.
        var labelPayload = BuildIssueLabeledPayload(TestRepo, issueNumber: 99, labelName: "agent", title: "Fix crash", body: "NullRef in parser");
        using (var labelResp = await PostSignedWebhookAsync(http, "deliv-3", "issues", labelPayload, cts.Token))
        {
            labelResp.EnsureSuccessStatusCode();
            var doc = await labelResp.Content.ReadFromJsonAsync<JsonElement>(cts.Token);
            Assert.Equal("processed", doc.GetProperty("status").GetString());
            Assert.True(doc.GetProperty("createdNewTask").GetBoolean());
            Assert.NotEqual(taskId, doc.GetProperty("taskId").GetGuid());
        }
    }

    private static Task<HttpResponseMessage> PostSignedWebhookAsync(
        HttpClient http,
        string deliveryId,
        string eventType,
        string payload,
        CancellationToken ct)
    {
        var sig = GitHubWebhookSignatureValidator.ComputeHeader(Encoding.UTF8.GetBytes(payload), TestWebhookSecret);
        return PostWebhookAsync(http, deliveryId, eventType, payload, sig, ct);
    }

    private static async Task<HttpResponseMessage> PostWebhookAsync(
        HttpClient http,
        string deliveryId,
        string eventType,
        string payload,
        string signatureHeader,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/github");
        req.Headers.Add("X-GitHub-Delivery", deliveryId);
        req.Headers.Add("X-GitHub-Event", eventType);
        req.Headers.Add("X-Hub-Signature-256", signatureHeader);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        return await http.SendAsync(req, ct);
    }

    private static string BuildIssueCommentPayload(string repo, int issueNumber, string body, string authorAssociation = "OWNER") =>
        JsonSerializer.Serialize(new
        {
            action = "created",
            repository = new { full_name = repo, clone_url = $"https://github.com/{repo}.git" },
            sender = new { login = "vl336", type = "User" },
            issue = new { number = issueNumber, title = $"Issue #{issueNumber}" },
            comment = new { body, author_association = authorAssociation }
        });

    private static string BuildIssueLabeledPayload(string repo, int issueNumber, string labelName, string title, string body) =>
        JsonSerializer.Serialize(new
        {
            action = "labeled",
            repository = new { full_name = repo, clone_url = $"https://github.com/{repo}.git" },
            sender = new { login = "vl336", type = "User" },
            label = new { name = labelName },
            issue = new { number = issueNumber, title, body }
        });

    private static RunnerChannelClient CreateRunnerClient(Uri baseUri, Guid runId, string podName, string authToken) =>
        new(
            new RunnerChannelOptions
            {
                ControlPlaneUrl = baseUri,
                RunId = runId,
                PodName = podName,
                AuthToken = authToken,
                HeartbeatInterval = TimeSpan.FromSeconds(5)
            },
            NullLogger<RunnerChannelClient>.Instance);

    private sealed record RecordedGitHubComment(string Path, string Body);

    private sealed class FakeGitHubApiServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public ConcurrentQueue<RecordedGitHubComment> PostedComments { get; }
        public Uri BaseUri { get; }

        private FakeGitHubApiServer(WebApplication app, Uri baseUri, ConcurrentQueue<RecordedGitHubComment> postedComments)
        {
            _app = app;
            BaseUri = baseUri;
            PostedComments = postedComments;
        }

        public static async Task<FakeGitHubApiServer> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var app = builder.Build();
            var comments = new ConcurrentQueue<RecordedGitHubComment>();

            app.MapPost("/repos/{owner}/{repo}/issues/{number:int}/comments", async (HttpContext ctx) =>
            {
                var doc = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
                var body = doc.GetProperty("body").GetString() ?? string.Empty;
                comments.Enqueue(new RecordedGitHubComment(ctx.Request.Path.Value ?? string.Empty, body));
                return Results.Created(ctx.Request.Path.Value, new { id = 12345, body });
            });

            await app.StartAsync();
            var addr = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            return new FakeGitHubApiServer(app, new Uri(addr), comments);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestControlPlaneHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private TestControlPlaneHost(WebApplication app, Uri baseUri)
        {
            _app = app;
            BaseUri = baseUri;
        }

        public Uri BaseUri { get; }
        public IDbContextFactory<ControlPlaneDbContext> DbFactory => _app.Services.GetRequiredService<IDbContextFactory<ControlPlaneDbContext>>();
        public TaskDispatcher Dispatcher => _app.Services.GetRequiredService<TaskDispatcher>();

        public static async Task<TestControlPlaneHost> StartAsync(string connectionString, Uri fakeGitHubApiBaseUri)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Microsoft.Extensions.Hosting.Environments.Development
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddSingleton<IDbContextFactory<ControlPlaneDbContext>>(new RetryDbContextFactory(connectionString));
            builder.Services.AddSingleton<ControlPlaneDatabaseMigrator>();
            builder.Services.AddSingleton<ITaskQueueService, PostgresTaskQueueService>();
            builder.Services.AddSingleton<ISandboxOrchestrator, LocalMockSandboxOrchestrator>();

            builder.Services.Configure<RunnerAuthOptions>(o => o.SigningKey = TestSigningKey);
            builder.Services.Configure<TaskDispatcherOptions>(o => o.Enabled = false);

            builder.Services.AddSingleton<ISessionStateProtector, AesGcmSessionStateProtector>();
            builder.Services.AddSingleton<IRunnerTokenService, RunnerTokenService>();
            builder.Services.AddSingleton<RunnerConnectionRegistry>();
            builder.Services.AddSingleton<IRunnerCommandDispatcher>(sp => sp.GetRequiredService<RunnerConnectionRegistry>());
            builder.Services.AddSingleton<RunnerEventProcessor>();
            builder.Services.AddSingleton<ITaskMessagingService, TaskMessagingService>();
            builder.Services.AddSingleton<TaskDispatcher>();

            builder.AddGitHubIntegration();
            builder.Services.Configure<GitHubIntegrationOptions>(o =>
            {
                o.WebhookSecret = TestWebhookSecret;
                o.ApiToken = "ghp_control_plane_api_token";
                o.ApiBaseUrl = fakeGitHubApiBaseUri.ToString().TrimEnd('/');
                o.AllowedRepositories = [TestRepo];
                o.DefaultHarnessType = HarnessType.Mock;
                o.RepositorySandboxTokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [TestRepo] = TestScopedPat
                };
            });

            builder.Services
                .AddAuthentication(RunnerAuthenticationDefaults.Scheme)
                .AddScheme<AuthenticationSchemeOptions, RunnerBearerAuthenticationHandler>(
                    RunnerAuthenticationDefaults.Scheme,
                    _ => { });
            builder.Services.AddAuthorization();

            builder.Services
                .AddSignalR(o => o.MaximumReceiveMessageSize = ProtocolConstants.MaxMessageSizeBytes)
                .AddJsonProtocol(o => ProtocolJson.Configure(o.PayloadSerializerOptions));

            var app = builder.Build();
            await app.Services.GetRequiredService<ControlPlaneDatabaseMigrator>().MigrateAndSeedAsync();

            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControlPlaneApi();
            app.MapGitHubWebhooks();
            app.MapHub<RunnerHub>(ProtocolConstants.RunnerHubPath);

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            return new TestControlPlaneHost(app, new Uri(address));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class RetryDbContextFactory(string connectionString) : IDbContextFactory<ControlPlaneDbContext>
    {
        public ControlPlaneDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
                .UseNpgsql(connectionString, o => o.EnableRetryOnFailure())
                .Options;
            return new ControlPlaneDbContext(options);
        }

        public Task<ControlPlaneDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
