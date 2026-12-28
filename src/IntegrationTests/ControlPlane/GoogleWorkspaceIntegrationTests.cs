using System.Net.Http.Json;
using System.Text.Json;
using ControlPlane.Api;
using ControlPlane.Data;
using ControlPlane.Integrations.GoogleWorkspace;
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
using PodRunner.Harness;
using PodRunner.Integrations;
using PodRunner.Security;
using PodRunner.Services;
using Shared.Protocol;

namespace IntegrationTests.ControlPlane;

public sealed class GoogleWorkspaceIntegrationTests(PostgresContainerFixture postgres)
    : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string TestSigningKey = "integration-test-gdocs-signing-key-at-least-32-bytes!";
    private const string TestClientId = "test-google-client-id.apps.googleusercontent.com";
    private const string TestClientSecret = "SUPER_SECRET_GOOGLE_CLIENT_SECRET";
    private const string TestRefreshToken = "1//SUPER_SECRET_GOOGLE_REFRESH_TOKEN";
    private const string TestAccessToken = "ya29.ephemeral-access-token-42";
    private const string TestDocId = "doc_test_12345";

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"gdocs-int-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task IndependentGoogleAuth_RefreshesTokenInControlPlane_AndPodReadsAndUpdatesGoogleDoc()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var fakeGoogle = await FakeGoogleServer.StartAsync(
            TestDocId,
            initialTitle: "Architecture Spec",
            initialText: "Status: DRAFT\n");
        await using var host = await TestControlPlaneHost.StartAsync(connString, fakeGoogle.BaseUri);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var http = new HttpClient { BaseAddress = host.BaseUri };

        // 1. Verify status endpoint reports configured=true without leaking ClientSecret or RefreshToken.
        var statusJson = await http.GetStringAsync("/api/integrations/google-workspace/status", cts.Token);
        Assert.Contains("\"configured\":true", statusJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(TestClientSecret, statusJson, StringComparison.Ordinal);
        Assert.DoesNotContain(TestRefreshToken, statusJson, StringComparison.Ordinal);

        // 2. Create Task 1 WITH google.docs.documentId and WITHOUT any agy HarnessProfileId (proving independence).
        var task1Resp = await http.PostAsJsonAsync(
            "/api/tasks",
            new CreateTaskRequest(
                Title: "Update Google Doc",
                Prompt: "Read and update spec",
                RepositoryUrl: "https://example.invalid/repo.git",
                BranchName: "ershov/gdocs",
                ProxyProfile: ControlPlaneDatabaseMigrator.DefaultProxyProfileName,
                HarnessType: HarnessType.Mock,
                HarnessProfileId: null,
                Options: new Dictionary<string, string>
                {
                    ["egressGuard.allowSkip"] = "true",
                    ["workspace.skipGit"] = "true",
                    ["google.docs.enabled"] = "true",
                    ["google.docs.documentId"] = TestDocId
                }),
            cts.Token);
        task1Resp.EnsureSuccessStatusCode();

        // 3. Create Task 2 WITHOUT google.docs.* -> must NOT receive Google Workspace config!
        var task2Resp = await http.PostAsJsonAsync(
            "/api/tasks",
            new CreateTaskRequest(
                Title: "Regular Task Without Google Docs",
                Prompt: "Normal work",
                RepositoryUrl: "https://example.invalid/repo.git",
                BranchName: "ershov/regular",
                ProxyProfile: ControlPlaneDatabaseMigrator.DefaultProxyProfileName,
                HarnessType: HarnessType.Mock,
                Options: new Dictionary<string, string>
                {
                    ["egressGuard.allowSkip"] = "true",
                    ["workspace.skipGit"] = "true"
                }),
            cts.Token);
        task2Resp.EnsureSuccessStatusCode();

        // Dispatch Task 1 -> ControlPlane refreshes OAuth token and injects ONLY ephemeral access_token config.
        var run1 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run1);
        Assert.False(string.IsNullOrWhiteSpace(run1!.GoogleWorkspaceConfigJson));
        Assert.Contains(TestAccessToken, run1.GoogleWorkspaceConfigJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(TestClientSecret, run1.GoogleWorkspaceConfigJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(TestRefreshToken, run1.GoogleWorkspaceConfigJson!, StringComparison.Ordinal);
        Assert.Equal(1, fakeGoogle.TokenRefreshCount);

        // Dispatch Task 2 -> receives NO Google Workspace config.
        var run2 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run2);
        Assert.Null(run2!.GoogleWorkspaceConfigJson);

        // 4. Execute Pod 1 -> harness reads & updates the Google Doc via GoogleDocsClient.
        await using var client = new RunnerChannelClient(
            new RunnerChannelOptions
            {
                ControlPlaneUrl = host.BaseUri,
                RunId = run1.RunId,
                PodName = run1.PodName,
                AuthToken = run1.AuthToken,
                HeartbeatInterval = TimeSpan.FromSeconds(5)
            },
            NullLogger<RunnerChannelClient>.Instance);

        var orchestrator = new RunOrchestrator(
            channelClient: client,
            egressGuard: new EgressGuard(new EgressGuardOptions(), NullLogger<EgressGuard>.Instance),
            proxyUri: null,
            controlPlaneUrl: host.BaseUri,
            workspacePreparer: null,
            harnessFactory: new HarnessRegistry([new GoogleDocsTestHarness()]),
            workspaceDirectory: Directory.CreateDirectory(Path.Combine(_tempRoot, "ws")).FullName,
            loggerFactory: NullLoggerFactory.Instance,
            googleWorkspaceConfigJson: run1.GoogleWorkspaceConfigJson);

        await client.ConnectAndReportReadyAsync(cts.Token);
        var startCmd = Assert.IsType<StartTaskCommand>(await client.Commands.ReadAsync(cts.Token));
        var outcome = await orchestrator.ExecuteRunAsync(startCmd, cts.Token);

        Assert.Equal(RunOutcome.Completed, outcome);
        Assert.Equal("Status: APPROVED\nUpdated by agent.", fakeGoogle.CurrentDocumentText);

        // Verify cached token is reused on subsequent calls without hitting /token again.
        var cachedConfig = await host.GoogleTokenService.BuildPodConfigJsonAsync(cts.Token);
        Assert.NotNull(cachedConfig);
        Assert.Equal(1, fakeGoogle.TokenRefreshCount);
    }

    private sealed class GoogleDocsTestHarness : IAgentHarness
    {
        public HarnessType HarnessType => HarnessType.Mock;

        public async Task<HarnessResult> RunAsync(HarnessExecutionContext context, CancellationToken cancellationToken = default)
        {
            var config = GoogleWorkspacePodRuntime.TryParse(context.GoogleWorkspaceConfigJson);
            if (config is null)
            {
                return new HarnessResult(RunOutcome.Failed, ErrorCode: "MISSING_GOOGLE_CONFIG", ErrorMessage: "No Google config.");
            }

            var docId = context.Command.Options!["google.docs.documentId"];
            using var docsClient = new GoogleDocsClient(config, context.ProxyEnvironment);

            var before = await docsClient.GetDocumentAsync(docId, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(before.Title, "Architecture Spec", StringComparison.Ordinal))
            {
                return new HarnessResult(RunOutcome.Failed, ErrorMessage: $"Unexpected title '{before.Title}'.");
            }

            await docsClient.ReplaceAllTextAsync(docId, "DRAFT", "APPROVED", cancellationToken).ConfigureAwait(false);
            await docsClient.AppendTextAsync(docId, "Updated by agent.", cancellationToken).ConfigureAwait(false);

            var after = await docsClient.GetDocumentAsync(docId, cancellationToken).ConfigureAwait(false);
            await context.Events.SendAgentMessageAsync(
                Guid.NewGuid(),
                $"Updated '{after.Title}': {after.PlainText}",
                isFinal: true,
                cancellationToken).ConfigureAwait(false);

            return new HarnessResult(RunOutcome.Completed, Summary: $"Updated doc {docId}");
        }
    }

    private sealed class FakeGoogleServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Lock _docLock = new();
        private string _documentText;
        private int _tokenRefreshCount;

        private FakeGoogleServer(WebApplication app, Uri baseUri, string initialText)
        {
            _app = app;
            BaseUri = baseUri;
            _documentText = initialText;
        }

        public Uri BaseUri { get; }
        public int TokenRefreshCount => Volatile.Read(ref _tokenRefreshCount);
        public string CurrentDocumentText
        {
            get { lock (_docLock) return _documentText; }
        }

        public static async Task<FakeGoogleServer> StartAsync(string docId, string initialTitle, string initialText)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var app = builder.Build();
            FakeGoogleServer? holder = null;

            app.MapPost("/token", async (HttpContext ctx) =>
            {
                var form = await ctx.Request.ReadFormAsync();
                if (form["grant_type"] != "refresh_token" ||
                    form["client_id"] != TestClientId ||
                    form["client_secret"] != TestClientSecret ||
                    form["refresh_token"] != TestRefreshToken)
                {
                    return Results.Unauthorized();
                }

                Interlocked.Increment(ref holder!._tokenRefreshCount);
                return Results.Ok(new
                {
                    access_token = TestAccessToken,
                    expires_in = 3600,
                    token_type = "Bearer"
                });
            });

            app.MapGet("/v1/documents/{id}", (HttpContext ctx, string id) =>
            {
                if (ctx.Request.Headers.Authorization.ToString() != $"Bearer {TestAccessToken}")
                {
                    return Results.Unauthorized();
                }

                if (id != docId)
                {
                    return Results.NotFound();
                }

                var text = holder!.CurrentDocumentText;
                return Results.Ok(new
                {
                    documentId = id,
                    title = initialTitle,
                    body = new
                    {
                        content = new[]
                        {
                            new
                            {
                                paragraph = new
                                {
                                    elements = new[]
                                    {
                                        new { textRun = new { content = text } }
                                    }
                                }
                            }
                        }
                    }
                });
            });

            app.MapPost("/v1/documents/{id}:batchUpdate", async (HttpContext ctx, string id) =>
            {
                if (ctx.Request.Headers.Authorization.ToString() != $"Bearer {TestAccessToken}")
                {
                    return Results.Unauthorized();
                }

                if (id != docId)
                {
                    return Results.NotFound();
                }

                var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
                lock (holder!._docLock)
                {
                    foreach (var req in body.GetProperty("requests").EnumerateArray())
                    {
                        if (req.TryGetProperty("insertText", out var insert))
                        {
                            holder._documentText += insert.GetProperty("text").GetString();
                        }
                        else if (req.TryGetProperty("replaceAllText", out var replace))
                        {
                            var find = replace.GetProperty("containsText").GetProperty("text").GetString() ?? string.Empty;
                            var repl = replace.GetProperty("replaceText").GetString() ?? string.Empty;
                            holder._documentText = holder._documentText.Replace(find, repl, StringComparison.Ordinal);
                        }
                    }
                }

                return Results.Ok(new { documentId = id });
            });

            await app.StartAsync();
            var addr = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            holder = new FakeGoogleServer(app, new Uri(addr), initialText);
            return holder;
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
        public TaskDispatcher Dispatcher => _app.Services.GetRequiredService<TaskDispatcher>();
        public IGoogleWorkspaceTokenService GoogleTokenService => _app.Services.GetRequiredService<IGoogleWorkspaceTokenService>();

        public static async Task<TestControlPlaneHost> StartAsync(string connectionString, Uri fakeGoogleBaseUri)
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

            builder.AddGoogleWorkspaceIntegration();
            var baseStr = fakeGoogleBaseUri.ToString().TrimEnd('/');
            builder.Services.Configure<GoogleWorkspaceOptions>(o =>
            {
                o.ClientId = TestClientId;
                o.ClientSecret = TestClientSecret;
                o.RefreshToken = TestRefreshToken;
                o.TokenEndpoint = $"{baseStr}/token";
                o.DocsApiBaseUrl = baseStr;
                o.DriveApiBaseUrl = $"{baseStr}/drive/v3";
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
            app.MapGoogleWorkspaceEndpoints();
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
