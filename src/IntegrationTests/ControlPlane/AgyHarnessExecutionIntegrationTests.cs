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

public sealed class AgyHarnessExecutionIntegrationTests(PostgresContainerFixture postgres)
    : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string TestSigningKey = "integration-test-agy-harness-key-at-least-32-bytes!";
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"agy-exec-int-{Guid.NewGuid():N}");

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
    public async Task FollowUpMessage_SpawnsSecondPodOnSamePvc_AndAgyContinuesWithPersistedWorkspaceFiles()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var host = await TestControlPlaneHost.StartAsync(connString);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var http = new HttpClient { BaseAddress = host.BaseUri };

        var fakeAgy = CreateFakeAgyExecutable("workspace");
        var profileId = await CreateProfileWithValidSessionAsync(host, "agy-exec-profile", cts.Token);

        // Shared directory simulating the task's persistent PVC mounted into Pod 1 and later Pod 2.
        var sharedPvcDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "pvc-shared")).FullName;

        // 1. Create Task and dispatch Run 1 (Pod 1).
        var taskId = await CreateAgyTaskAsync(http, "Agy Persistent Workspace Task", "Create initial work", profileId, cts.Token);
        var run1 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run1);
        Assert.Equal(taskId, run1!.TaskId);

        var outcome1 = await ExecuteAgyPodAsync(
            host.BaseUri,
            run1,
            fakeAgy,
            sharedPvcDir,
            Path.Combine(_tempRoot, "home-pod1"),
            cts.Token);
        Assert.Equal(RunOutcome.Completed, outcome1);
        Assert.True(File.Exists(Path.Combine(sharedPvcDir, "agy-work.log")));

        // 2. Send a follow-up user message AFTER Pod 1 completed -> re-queues task onto a new Pod on the SAME PVC.
        var msgResp = await http.PostAsJsonAsync(
            $"/api/tasks/{taskId}/messages",
            new SendMessageRequest("Continue work on existing files"),
            cts.Token);
        msgResp.EnsureSuccessStatusCode();

        var run2 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run2);
        Assert.Equal(taskId, run2!.TaskId);
        Assert.NotEqual(run1.RunId, run2.RunId);
        Assert.Equal(run1.PvcName, run2.PvcName); // Same PVC reused!

        var outcome2 = await ExecuteAgyPodAsync(
            host.BaseUri,
            run2,
            fakeAgy,
            sharedPvcDir,
            Path.Combine(_tempRoot, "home-pod2"),
            cts.Token);
        Assert.Equal(RunOutcome.Completed, outcome2);

        // Verify Pod 2 saw the file created by Pod 1 and appended to it.
        var workLines = File.ReadAllLines(Path.Combine(sharedPvcDir, "agy-work.log"));
        Assert.Equal(2, workLines.Length);
        Assert.Contains("Create initial work", workLines[0], StringComparison.Ordinal);
        Assert.Contains("Continue work on existing files", workLines[1], StringComparison.Ordinal);

        await using var db = await host.DbFactory.CreateDbContextAsync(cts.Token);
        var taskMessages = await db.TaskMessages
            .AsNoTracking()
            .Where(m => m.TaskId == taskId && m.Kind == TaskMessageKind.AgentMessage)
            .ToListAsync(cts.Token);
        Assert.Contains(taskMessages, m => m.Content.Contains("existingLines=1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QuotaExceeded429_TransitionsProfileToCooldown_BlocksQueueUntilExpiry_AndRecoversToActive()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var host = await TestControlPlaneHost.StartAsync(connString);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var http = new HttpClient { BaseAddress = host.BaseUri };

        var quotaAgy = CreateFakeAgyExecutable("quota429");
        var okAgy = CreateFakeAgyExecutable("workspace");
        var profileId = await CreateProfileWithValidSessionAsync(host, "agy-quota-profile", cts.Token);

        var task1Id = await CreateAgyTaskAsync(http, "Task 1 - Hits 429", "Trigger quota limit", profileId, cts.Token);
        var task2Id = await CreateAgyTaskAsync(http, "Task 2 - Waits For Cooldown", "Run after cooldown", profileId, cts.Token);

        // Run Task 1 -> agy exits with 429 RESOURCE_EXHAUSTED (retry-after: 600).
        var run1 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run1);
        Assert.Equal(task1Id, run1!.TaskId);

        var outcome1 = await ExecuteAgyPodAsync(
            host.BaseUri,
            run1,
            quotaAgy,
            Directory.CreateDirectory(Path.Combine(_tempRoot, "pvc-q1")).FullName,
            Path.Combine(_tempRoot, "home-q1"),
            cts.Token);
        Assert.Equal(RunOutcome.Failed, outcome1);

        // Verify profile is in Cooldown with CooldownUntil in the future.
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            var profile = await db.HarnessAccountProfiles.AsNoTracking().SingleAsync(p => p.Id == profileId, cts.Token);
            Assert.Equal(HarnessAccountStatus.Cooldown, profile.Status);
            Assert.NotNull(profile.CooldownUntil);
            Assert.True(profile.CooldownUntil!.Value > DateTimeOffset.UtcNow.AddSeconds(500));

            var run1Entity = await db.TaskRuns.AsNoTracking().SingleAsync(r => r.Id == run1.RunId, cts.Token);
            Assert.Equal(ProtocolErrorCodes.QuotaExceeded, run1Entity.ErrorCode);
        }

        // Queue MUST NOT claim Task 2 while Cooldown is active.
        var blocked = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.Null(blocked);

        // Simulate Cooldown expiry in DB -> Task 2 is now claimed, completes, and profile returns to Active!
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            await db.HarnessAccountProfiles
                .Where(p => p.Id == profileId)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(p => p.CooldownUntil, DateTimeOffset.UtcNow.AddSeconds(-5)),
                    cts.Token);
        }

        var run2 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run2);
        Assert.Equal(task2Id, run2!.TaskId);

        var outcome2 = await ExecuteAgyPodAsync(
            host.BaseUri,
            run2,
            okAgy,
            Directory.CreateDirectory(Path.Combine(_tempRoot, "pvc-q2")).FullName,
            Path.Combine(_tempRoot, "home-q2"),
            cts.Token);
        Assert.Equal(RunOutcome.Completed, outcome2);

        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            var profile = await db.HarnessAccountProfiles.AsNoTracking().SingleAsync(p => p.Id == profileId, cts.Token);
            Assert.Equal(HarnessAccountStatus.Active, profile.Status);
            Assert.Null(profile.CooldownUntil);
        }
    }

    private async Task<Guid> CreateProfileWithValidSessionAsync(TestControlPlaneHost host, string name, CancellationToken ct)
    {
        var seedHome = Path.Combine(_tempRoot, $"seed-{name}");
        var agyDir = Path.Combine(seedHome, ".gemini", "antigravity-cli");
        Directory.CreateDirectory(agyDir);
        File.WriteAllText(Path.Combine(agyDir, "session.txt"), "VALID");
        var bundle = AgySessionStore.CaptureBundle(seedHome)!;
        var encrypted = host.SessionProtector.Encrypt(bundle);

        var profileId = Guid.NewGuid();
        await using var db = await host.DbFactory.CreateDbContextAsync(ct);
        db.HarnessAccountProfiles.Add(new HarnessAccountProfile
        {
            Id = profileId,
            Name = name,
            HarnessType = HarnessType.Agy,
            Status = HarnessAccountStatus.Active,
            SessionStateEncrypted = encrypted,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return profileId;
    }

    private static async Task<Guid> CreateAgyTaskAsync(
        HttpClient http,
        string title,
        string prompt,
        Guid harnessProfileId,
        CancellationToken ct)
    {
        var resp = await http.PostAsJsonAsync(
            "/api/tasks",
            new CreateTaskRequest(
                Title: title,
                Prompt: prompt,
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

    private static async Task<RunOutcome> ExecuteAgyPodAsync(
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
        var agyHarness = new AgyAgentHarness(
            authAdapter,
            NullLogger<AgyAgentHarness>.Instance,
            new AgyHarnessOptions { Executable = fakeAgyExecutable });

        // Override HOME via a thin wrapper that injects our isolated per-pod home directory.
        var wrappedHarness = new HomePinnedHarness(agyHarness, homeDir);

        var orchestrator = new RunOrchestrator(
            channelClient: client,
            egressGuard: new EgressGuard(new EgressGuardOptions(), NullLogger<EgressGuard>.Instance),
            proxyUri: null,
            controlPlaneUrl: controlPlaneUri,
            workspacePreparer: null,
            harnessFactory: new HarnessRegistry([wrappedHarness]),
            workspaceDirectory: workspaceDir,
            loggerFactory: NullLoggerFactory.Instance,
            initialSessionBundleBase64: dispatched.SessionBundleBase64);

        await client.ConnectAndReportReadyAsync(ct);
        var startCmd = Assert.IsType<StartTaskCommand>(await client.Commands.ReadAsync(ct));
        return await orchestrator.ExecuteRunAsync(startCmd, ct);
    }

    private sealed class HomePinnedHarness(IAgentHarness inner, string homeDirectory) : IAgentHarness
    {
        public HarnessType HarnessType => inner.HarnessType;

        public Task<HarnessResult> RunAsync(HarnessExecutionContext context, CancellationToken cancellationToken = default) =>
            inner.RunAsync(context with { HomeDirectory = homeDirectory }, cancellationToken);
    }

    private string CreateFakeAgyExecutable(string mode)
    {
        Directory.CreateDirectory(_tempRoot);

        if (OperatingSystem.IsWindows())
        {
            var psFile = Path.Combine(_tempRoot, $"fake-agy-{mode}.ps1");
            var scriptPath = Path.Combine(_tempRoot, $"fake-agy-{mode}.cmd");
            var psBody = mode == "quota429"
                ? """
                  if ($args.Count -ge 2 -and $args[0] -eq 'login' -and $args[1] -eq '--status') {
                    $sessionFile = Join-Path $env:HOME '.gemini\antigravity-cli\session.txt'
                    if (Test-Path $sessionFile) { exit 0 }
                    exit 1
                  }
                  $null = [Console]::In.ReadLine()
                  [Console]::Out.WriteLine('{"type":"error","error":"HTTP 429 RESOURCE_EXHAUSTED: retry-after: 600"}')
                  [Console]::Out.Flush()
                  exit 1
                  """
                : """
                  if ($args.Count -ge 2 -and $args[0] -eq 'login' -and $args[1] -eq '--status') {
                    $sessionFile = Join-Path $env:HOME '.gemini\antigravity-cli\session.txt'
                    if (Test-Path $sessionFile) { exit 0 }
                    exit 1
                  }
                  while (($line = [Console]::In.ReadLine()) -ne $null) {
                    if ([string]::IsNullOrWhiteSpace($line)) { continue }
                    $obj = $line | ConvertFrom-Json
                    $prompt = $obj.message.content
                    $logFile = Join-Path (Get-Location) 'agy-work.log'
                    $existing = if (Test-Path $logFile) { @(Get-Content $logFile).Count } else { 0 }
                    Add-Content -Path $logFile -Value $prompt
                    [Console]::Out.WriteLine('{"type":"tool_use","name":"write_file","status":"ok"}')
                    $res = @{ type = 'result'; result = "Done ($prompt) existingLines=$existing"; is_error = $false } | ConvertTo-Json -Compress
                    [Console]::Out.WriteLine($res)
                    [Console]::Out.Flush()
                  }
                  exit 0
                  """;

            File.WriteAllText(psFile, psBody);
            File.WriteAllText(scriptPath, $"@echo off\r\npowershell -NoProfile -ExecutionPolicy Bypass -File \"{psFile}\" %*\r\nexit /b %ERRORLEVEL%\r\n");
            return scriptPath;
        }
        else
        {
            var scriptPath = Path.Combine(_tempRoot, $"fake-agy-{mode}.sh");
            var sh = mode == "quota429"
                ? """
                  #!/usr/bin/env sh
                  if [ "${1:-}" = "login" ] && [ "${2:-}" = "--status" ]; then
                    [ -f "$HOME/.gemini/antigravity-cli/session.txt" ] && exit 0 || exit 1
                  fi
                  IFS= read -r _
                  printf '{"type":"error","error":"HTTP 429 RESOURCE_EXHAUSTED: retry-after: 600"}\n'
                  exit 1
                  """
                : """
                  #!/usr/bin/env sh
                  if [ "${1:-}" = "login" ] && [ "${2:-}" = "--status" ]; then
                    [ -f "$HOME/.gemini/antigravity-cli/session.txt" ] && exit 0 || exit 1
                  fi
                  while IFS= read -r line; do
                    [ -z "$line" ] && continue
                    existing=0
                    [ -f "./agy-work.log" ] && existing=$(wc -l < "./agy-work.log" | tr -d ' ')
                    echo "$line" >> "./agy-work.log"
                    printf '{"type":"tool_use","name":"write_file","status":"ok"}\n'
                    printf '{"type":"result","result":"Done existingLines=%s","is_error":false}\n' "$existing"
                  done
                  exit 0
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
