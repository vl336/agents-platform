using System.Net.Http.Json;
using System.Text.Json;
using ControlPlane.Api;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using ControlPlane.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Client;
using PodRunner.Harness;
using PodRunner.Security;
using PodRunner.Services;
using Shared.Protocol;

namespace IntegrationTests.ControlPlane;

public sealed class AgyAuthAndSessionIntegrationTests(PostgresContainerFixture postgres)
    : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string TestSigningKey = "integration-test-agy-session-key-at-least-32-bytes!";
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"agy-auth-int-{Guid.NewGuid():N}");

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
    public async Task InteractiveAuth_SavesEncryptedSession_AndDifferentTaskWithDifferentPvcReusesItWithoutReauth()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var host = await TestControlPlaneHost.StartAsync(connString);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var http = new HttpClient { BaseAddress = host.BaseUri };

        var fakeAgy = CreateFakeAgyExecutable();

        // 1. Create a HarnessAccountProfile via ControlPlane API.
        var createProfileResp = await http.PostAsJsonAsync(
            "/api/harness-profiles",
            new CreateHarnessProfileRequest("agy-primary", HarnessType.Agy),
            cts.Token);
        createProfileResp.EnsureSuccessStatusCode();
        var profileDoc = await createProfileResp.Content.ReadFromJsonAsync<JsonElement>(cts.Token);
        var profileId = profileDoc.GetProperty("id").GetGuid();

        // 2. Create Task 1 (will get PVC 1) assigned to this profile.
        var task1Id = await CreateTaskViaApiAsync(http, "Task 1 - Initial Login", profileId, cts.Token);

        var run1 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run1);
        Assert.Equal(task1Id, run1!.TaskId);
        Assert.Null(run1.SessionBundleBase64);

        var home1 = Path.Combine(_tempRoot, "pod1-home");
        var ws1 = Path.Combine(_tempRoot, "pod1-ws");

        // Run Pod 1 in parallel with operator polling for AuthRequest and submitting the auth code via API.
        var pod1Task = ExecutePodAsync(host.BaseUri, run1, fakeAgy, ws1, home1, cts.Token);

        // Wait until ControlPlane records the AuthRequest in TaskMessages.
        var authRequestId = await WaitForAuthRequestIdAsync(host.DbFactory, task1Id, cts.Token);

        var submitCodeResp = await http.PostAsJsonAsync(
            $"/api/tasks/{task1Id}/auth-code",
            new SubmitAuthCodeRequest(authRequestId, "VALID-CODE-42"),
            cts.Token);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, submitCodeResp.StatusCode);

        var outcome1 = await pod1Task;
        Assert.Equal(RunOutcome.Completed, outcome1);

        // Verify encrypted session is persisted on HarnessAccountProfile and NEVER stored in plaintext in TaskMessages.
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            var profile = await db.HarnessAccountProfiles.AsNoTracking().SingleAsync(p => p.Id == profileId, cts.Token);
            Assert.Equal(HarnessAccountStatus.Active, profile.Status);
            Assert.NotNull(profile.SessionStateEncrypted);
            Assert.StartsWith("v1:", profile.SessionStateEncrypted!, StringComparison.Ordinal);

            var decrypted = host.SessionProtector.Decrypt(profile.SessionStateEncrypted!);
            Assert.NotEqual(decrypted, profile.SessionStateEncrypted);

            var messages = await db.TaskMessages.AsNoTracking().Where(m => m.TaskId == task1Id).ToListAsync(cts.Token);
            Assert.DoesNotContain(messages, m => m.Content.Contains(decrypted, StringComparison.Ordinal));
            Assert.DoesNotContain(messages, m => m.Content.Contains("VALID-CODE-42", StringComparison.Ordinal));
            Assert.Contains(messages, m => m.Kind == TaskMessageKind.SystemEvent && m.Content == "Harness session state updated.");
        }

        // Verify GET /api/harness-profiles exposes HasSessionState=true but never returns ciphertext.
        var profilesJson = await http.GetStringAsync("/api/harness-profiles", cts.Token);
        Assert.Contains("\"hasSessionState\":true", profilesJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sessionStateEncrypted", profilesJson, StringComparison.OrdinalIgnoreCase);

        // 3. Create Task 2 (DIFFERENT TaskId & DIFFERENT PVC!) on the SAME HarnessProfileId.
        var task2Id = await CreateTaskViaApiAsync(http, "Task 2 - Reuse Session", profileId, cts.Token);
        Assert.NotEqual(task1Id, task2Id);

        var run2 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run2);
        Assert.Equal(task2Id, run2!.TaskId);
        Assert.NotEqual(run1.PvcName, run2.PvcName);
        Assert.False(string.IsNullOrWhiteSpace(run2.SessionBundleBase64));

        var home2 = Path.Combine(_tempRoot, "pod2-home");
        var ws2 = Path.Combine(_tempRoot, "pod2-ws");

        var outcome2 = await ExecutePodAsync(host.BaseUri, run2, fakeAgy, ws2, home2, cts.Token);
        Assert.Equal(RunOutcome.Completed, outcome2);

        // Verify Task 2 completed WITHOUT any AuthRequest!
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            var authRequestsForTask2 = await db.TaskMessages
                .AsNoTracking()
                .Where(m => m.TaskId == task2Id && m.Kind == TaskMessageKind.AuthRequest)
                .ToListAsync(cts.Token);
            Assert.Empty(authRequestsForTask2);
        }
    }

    [Fact]
    public async Task InvalidStoredSession_FailsFastWithNeedsReauth_AndBlocksNextQueuedTaskUntilReset()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var host = await TestControlPlaneHost.StartAsync(connString);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var http = new HttpClient { BaseAddress = host.BaseUri };

        var fakeAgy = CreateFakeAgyExecutable();

        // Seed an expired session bundle into a HarnessAccountProfile.
        var seedHome = Path.Combine(_tempRoot, "expired-seed");
        var agyDir = Path.Combine(seedHome, ".gemini", "antigravity-cli");
        Directory.CreateDirectory(agyDir);
        File.WriteAllText(Path.Combine(agyDir, "session.txt"), "EXPIRED");
        var expiredBundle = AgySessionStore.CaptureBundle(seedHome)!;
        var encryptedExpired = host.SessionProtector.Encrypt(expiredBundle);

        var profileId = Guid.NewGuid();
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            db.HarnessAccountProfiles.Add(new HarnessAccountProfile
            {
                Id = profileId,
                Name = "agy-expired",
                HarnessType = HarnessType.Agy,
                Status = HarnessAccountStatus.Active,
                SessionStateEncrypted = encryptedExpired,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(cts.Token);
        }

        // Queue TWO tasks on the same profile.
        var task1Id = await CreateTaskViaApiAsync(http, "Task 1 - Hits Expired Session", profileId, cts.Token);
        var task2Id = await CreateTaskViaApiAsync(http, "Task 2 - Must Wait For Reauth", profileId, cts.Token);

        // Dispatch & execute Task 1 -> fails fast with NEEDS_REAUTH (0 retries).
        var run1 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run1);
        Assert.Equal(task1Id, run1!.TaskId);

        var outcome1 = await ExecutePodAsync(
            host.BaseUri,
            run1,
            fakeAgy,
            Path.Combine(_tempRoot, "ws-fail"),
            Path.Combine(_tempRoot, "home-fail"),
            cts.Token);
        Assert.Equal(RunOutcome.Failed, outcome1);

        // Profile must now be NeedsReauth, and Task 2 must NOT be claimed by the queue/dispatcher.
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            var profile = await db.HarnessAccountProfiles.AsNoTracking().SingleAsync(p => p.Id == profileId, cts.Token);
            Assert.Equal(HarnessAccountStatus.NeedsReauth, profile.Status);
            Assert.False(string.IsNullOrWhiteSpace(profile.StatusReason));

            var run1Entity = await db.TaskRuns.AsNoTracking().SingleAsync(r => r.Id == run1.RunId, cts.Token);
            Assert.Equal(ProtocolErrorCodes.NeedsReauth, run1Entity.ErrorCode);
        }

        var blockedDispatch = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.Null(blockedDispatch);

        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            var task2 = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task2Id, cts.Token);
            Assert.Equal(AgentTaskStatus.Pending, task2.Status);
        }

        // Operator resets profile auth (clearing broken session) -> Task 2 can now be dispatched!
        var resetResp = await http.PostAsJsonAsync(
            $"/api/harness-profiles/{profileId}/reset-auth",
            new ResetHarnessProfileAuthRequest(ClearSession: true),
            cts.Token);
        resetResp.EnsureSuccessStatusCode();

        var run2 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run2);
        Assert.Equal(task2Id, run2!.TaskId);
        Assert.Null(run2.SessionBundleBase64);
    }

    [Fact]
    public async Task CorruptedEncryptedSessionInDatabase_MarksProfileNeedsReauth_AndBlocksNextTask()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var host = await TestControlPlaneHost.StartAsync(connString);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var http = new HttpClient { BaseAddress = host.BaseUri };

        var profileId = Guid.NewGuid();
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            db.HarnessAccountProfiles.Add(new HarnessAccountProfile
            {
                Id = profileId,
                Name = "agy-corrupt-cipher",
                HarnessType = HarnessType.Agy,
                Status = HarnessAccountStatus.Active,
                SessionStateEncrypted = "v1:not-valid-ciphertext-payload",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(cts.Token);
        }

        var task1Id = await CreateTaskViaApiAsync(http, "Task 1 - Corrupt Cipher", profileId, cts.Token);
        var task2Id = await CreateTaskViaApiAsync(http, "Task 2 - Must Stay Pending", profileId, cts.Token);

        // First dispatch hits decrypt failure -> marks profile NeedsReauth and fails Run 1 with NEEDS_REAUTH.
        var first = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.Null(first);

        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            var profile = await db.HarnessAccountProfiles.AsNoTracking().SingleAsync(p => p.Id == profileId, cts.Token);
            Assert.Equal(HarnessAccountStatus.NeedsReauth, profile.Status);

            var task1 = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task1Id, cts.Token);
            Assert.Equal(AgentTaskStatus.Failed, task1.Status);

            var task2 = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task2Id, cts.Token);
            Assert.Equal(AgentTaskStatus.Pending, task2.Status);
        }

        // Second dispatch must NOT claim Task 2 while profile is NeedsReauth.
        var second = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.Null(second);
    }

    private static async Task<Guid> CreateTaskViaApiAsync(
        HttpClient http,
        string title,
        Guid harnessProfileId,
        CancellationToken ct)
    {
        var resp = await http.PostAsJsonAsync(
            "/api/tasks",
            new CreateTaskRequest(
                Title: title,
                Prompt: "Verify agy auth",
                RepositoryUrl: "https://example.invalid/repo.git",
                BranchName: "ershov/test",
                ProxyProfile: ControlPlaneDatabaseMigrator.DefaultProxyProfileName,
                HarnessType: HarnessType.Agy,
                HarnessProfileId: harnessProfileId,
                Options: new Dictionary<string, string>
                {
                    ["egressGuard.allowSkip"] = "true",
                    ["workspace.skipGit"] = "true"
                }),
            ct);
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        return doc.GetProperty("id").GetGuid();
    }

    private static async Task<Guid> WaitForAuthRequestIdAsync(
        IDbContextFactory<ControlPlaneDbContext> dbFactory,
        Guid taskId,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var msg = await db.TaskMessages
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.TaskId == taskId && m.Kind == TaskMessageKind.AuthRequest, ct);
            if (msg is not null && !string.IsNullOrWhiteSpace(msg.MetadataJson))
            {
                var doc = JsonDocument.Parse(msg.MetadataJson);
                return doc.RootElement.GetProperty("requestId").GetGuid();
            }

            await Task.Delay(50, ct);
        }

        throw new TimeoutException("Timed out waiting for AuthRequest message.");
    }

    private static async Task<RunOutcome> ExecutePodAsync(
        Uri controlPlaneUri,
        DispatchedSandboxRun dispatched,
        string fakeAgyExecutable,
        string workspaceDir,
        string homeDir,
        CancellationToken ct)
    {
        await using var client = new RunnerChannelClient(
            new RunnerChannelOptions
            {
                ControlPlaneUrl = controlPlaneUri,
                RunId = dispatched.RunId,
                PodName = dispatched.PodName,
                AuthToken = dispatched.AuthToken,
                HeartbeatInterval = TimeSpan.FromSeconds(5)
            },
            NullLogger<RunnerChannelClient>.Instance);

        var authAdapter = new AgyAuthAdapter(
            NullLogger<AgyAuthAdapter>.Instance,
            new AgyAuthOptions { Executable = fakeAgyExecutable });
        var harness = new AgyAuthTestHarness(authAdapter, homeDir);

        var orchestrator = new RunOrchestrator(
            channelClient: client,
            egressGuard: new EgressGuard(new EgressGuardOptions(), NullLogger<EgressGuard>.Instance),
            proxyUri: null,
            controlPlaneUrl: controlPlaneUri,
            workspacePreparer: null,
            harnessFactory: new HarnessRegistry([harness]),
            workspaceDirectory: workspaceDir,
            loggerFactory: NullLoggerFactory.Instance,
            initialSessionBundleBase64: dispatched.SessionBundleBase64);

        await client.ConnectAndReportReadyAsync(ct);
        var startCmd = Assert.IsType<StartTaskCommand>(await client.Commands.ReadAsync(ct));
        return await orchestrator.ExecuteRunAsync(startCmd, ct);
    }

    private sealed class AgyAuthTestHarness(IAgyAuthAdapter authAdapter, string homeDirectory) : IAgentHarness
    {
        public HarnessType HarnessType => HarnessType.Agy;

        public async Task<HarnessResult> RunAsync(HarnessExecutionContext context, CancellationToken cancellationToken = default)
        {
            var auth = await authAdapter.EnsureAuthenticatedAsync(
                new AgyAuthContext(
                    WorkspaceDirectory: context.WorkspaceDirectory,
                    HomeDirectory: homeDirectory,
                    ProxyEnvironment: context.ProxyEnvironment,
                    AuthHandler: context.AuthHandler,
                    Events: context.Events,
                    InitialSessionBundleBase64: context.InitialSessionBundleBase64),
                cancellationToken).ConfigureAwait(false);

            if (!auth.Succeeded)
            {
                return new HarnessResult(
                    RunOutcome.Failed,
                    Summary: auth.ErrorMessage,
                    ErrorCode: auth.ErrorCode,
                    ErrorMessage: auth.ErrorMessage);
            }

            return new HarnessResult(
                RunOutcome.Completed,
                Summary: auth.ReusedExistingSession
                    ? "Authenticated via reused session."
                    : "Authenticated via interactive login.");
        }
    }

    private string CreateFakeAgyExecutable()
    {
        Directory.CreateDirectory(_tempRoot);

        if (OperatingSystem.IsWindows())
        {
            var scriptPath = Path.Combine(_tempRoot, "fake-agy.cmd");
            var lines = new[]
            {
                "@echo off",
                "set \"SESSION_FILE=%HOME%\\.gemini\\antigravity-cli\\session.txt\"",
                "if \"%~1\"==\"login\" if \"%~2\"==\"--status\" goto :status",
                "if \"%~1\"==\"login\" if \"%~2\"==\"--no-browser\" goto :login",
                "exit /b 2",
                ":status",
                "if not exist \"%SESSION_FILE%\" (",
                "  echo Error: not signed in 1>&2",
                "  exit /b 1",
                ")",
                "set /p STATE=<\"%SESSION_FILE%\"",
                "if \"%STATE%\"==\"VALID\" (",
                "  echo Signed in as test@example.com",
                "  exit /b 0",
                ")",
                "echo Error 401 invalid_grant: token expired 1>&2",
                "exit /b 1",
                ":login",
                "echo Open this URL in a browser to sign in with Google:",
                "echo.",
                "echo   https://accounts.google.com/o/oauth2/auth?client_id=test^&response_type=code",
                "echo.",
                "echo Paste the authorization code and press Enter:",
                "set /p AUTHCODE=",
                "if \"%AUTHCODE%\"==\"VALID-CODE-42\" (",
                "  if not exist \"%HOME%\\.gemini\\antigravity-cli\" mkdir \"%HOME%\\.gemini\\antigravity-cli\"",
                "  echo VALID>\"%SESSION_FILE%\"",
                "  echo Signed in successfully.",
                "  exit /b 0",
                ")",
                "echo Error 403 access_denied: invalid authorization code 1>&2",
                "exit /b 1"
            };
            File.WriteAllText(scriptPath, string.Join("\r\n", lines) + "\r\n");
            return scriptPath;
        }
        else
        {
            var scriptPath = Path.Combine(_tempRoot, "fake-agy.sh");
            const string sh = """
                #!/usr/bin/env sh
                set -eu
                SESSION_FILE="$HOME/.gemini/antigravity-cli/session.txt"
                if [ "${1:-}" = "login" ] && [ "${2:-}" = "--status" ]; then
                  if [ ! -f "$SESSION_FILE" ]; then
                    echo "Error: not signed in" >&2
                    exit 1
                  fi
                  STATE="$(cat "$SESSION_FILE")"
                  if [ "$STATE" = "VALID" ]; then
                    echo "Signed in as test@example.com"
                    exit 0
                  fi
                  echo "Error 401 invalid_grant: token expired" >&2
                  exit 1
                fi
                if [ "${1:-}" = "login" ] && [ "${2:-}" = "--no-browser" ]; then
                  echo "Open this URL in a browser to sign in with Google:"
                  echo ""
                  echo "  https://accounts.google.com/o/oauth2/auth?client_id=test&response_type=code"
                  echo ""
                  echo "Paste the authorization code and press Enter:"
                  IFS= read -r AUTHCODE
                  if [ "$AUTHCODE" = "VALID-CODE-42" ]; then
                    mkdir -p "$HOME/.gemini/antigravity-cli"
                    printf "VALID" > "$SESSION_FILE"
                    echo "Signed in successfully."
                    exit 0
                  fi
                  echo "Error 403 access_denied: invalid authorization code" >&2
                  exit 1
                fi
                exit 2
                """;
            File.WriteAllText(scriptPath, sh.Replace("\r\n", "\n"));
            File.SetUnixFileMode(
                scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return scriptPath;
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
        public ISessionStateProtector SessionProtector => _app.Services.GetRequiredService<ISessionStateProtector>();

        public static async Task<TestControlPlaneHost> StartAsync(string connectionString)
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
            builder.Services.AddSingleton<GitHubSandboxTokenProvider>();
            builder.Services.AddSingleton<TaskDispatcher>();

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
