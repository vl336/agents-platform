using System.Net;
using System.Security.Claims;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using ControlPlane.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using PodRunner.Client;
using Shared.Protocol;

namespace IntegrationTests.ControlPlane;

public sealed class RunnerHubAndMessagingIntegrationTests(PostgresContainerFixture postgres)
    : IClassFixture<PostgresContainerFixture>
{
    private const string TestSigningKey = "integration-test-signing-key-at-least-32-bytes!";

    [Fact]
    public async Task EndToEnd_LiveMessageDelivery_AndWakeUpNewPodOnSamePvc_PersistsFullHistory()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var host = await TestControlPlaneHost.StartAsync(connString, proxy =>
        {
            proxy.Host = "custom-proxy.proxy-system.svc.cluster.local";
            proxy.Port = 10842;
            proxy.ExpectedExitIp = "203.0.113.55";
            proxy.ExpectedExitCidr = "203.0.113.0/24";
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // 1. Create a Pending task in PostgreSQL.
        var taskId = Guid.NewGuid();
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId,
                Title = "T3.3 E2E Task",
                Prompt = "Initial prompt",
                Status = AgentTaskStatus.Pending,
                RepositoryUrl = "https://example.invalid/repo.git",
                BranchName = "ershov/test",
                HarnessType = HarnessType.Mock
            });
            await db.SaveChangesAsync(cts.Token);
        }

        // 2. Dispatch Run #1 -> creates PVC + Pod1 + Runner Token.
        var run1 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run1);
        Assert.Equal(taskId, run1!.AgentTaskId);
        Assert.Equal("custom-proxy.proxy-system.svc.cluster.local", host.Orchestrator.LastLaunchSpec?.ProxyHost);
        Assert.Equal(10842, host.Orchestrator.LastLaunchSpec?.ProxyPort);

        // 3. Connect real PodRunner RunnerChannelClient for Run #1.
        await using (var runner1 = CreateRunnerClient(host.BaseUri, run1.TaskRunId, run1.SandboxId, run1.AuthToken))
        {
            await runner1.ConnectAndReportReadyAsync(cts.Token);

            // ControlPlane automatically sends StartTaskCommand upon PodReadyEvent.
            var firstCmd = await runner1.Commands.ReadAsync(cts.Token);
            var start1 = Assert.IsType<StartTaskCommand>(firstCmd);
            Assert.Equal("Initial prompt", start1.Prompt);
            Assert.Null(start1.ResumeSessionId);
            Assert.Equal("203.0.113.55", start1.ExpectedExitIp);
            Assert.Equal("203.0.113.0/24", start1.ExpectedExitCidr);

            await runner1.SendStatusChangedAsync(RunStatus.VerifyingProxy, "Checking proxy", cts.Token);
            await runner1.SendStatusChangedAsync(RunStatus.PreparingWorkspace, "Preparing git", cts.Token);
            await runner1.SendStatusChangedAsync(RunStatus.Running, "Running mock", cts.Token);
            await runner1.SendHarnessSessionAsync("agy-conv-123", cts.Token);

            // 4. Scenario A: deliver a live user message while Pod1 is active.
            var liveRoute = await host.Messaging.SendUserMessageAsync(taskId, "Live message while running", cts.Token);
            Assert.True(liveRoute.DeliveredLive);
            Assert.False(liveRoute.RequeuedForNewPod);
            Assert.Equal(run1.TaskRunId, liveRoute.ActiveRunId);

            var liveCmd = await runner1.Commands.ReadAsync(cts.Token);
            var userMsgCmd = Assert.IsType<UserMessageCommand>(liveCmd);
            Assert.Equal("Live message while running", userMsgCmd.Content);
            Assert.Equal(liveRoute.MessageId, userMsgCmd.MessageId);

            await runner1.SendLogAsync(RunLogLevel.Info, RunLogSource.Harness, "Handled live message", cts.Token);
            await runner1.SendAgentMessageAsync(Guid.NewGuid(), "Reply to live message", isFinal: true, cts.Token);
            await runner1.SendCompletedAsync(RunOutcome.Completed, summary: "Run 1 done", cancellationToken: cts.Token);
        }

        // Pod1 was cleaned up after completion, volume remains on the task.
        Assert.Empty(await host.Orchestrator.ListManagedSandboxesAsync(cts.Token));

        // 5. Scenario B: send a new user message AFTER Pod1 completed -> re-queues task & wakes up Pod2 on same PVC.
        var wakeupRoute = await host.Messaging.SendUserMessageAsync(taskId, "Follow-up waking up new pod", cts.Token);
        Assert.False(wakeupRoute.DeliveredLive);
        Assert.True(wakeupRoute.RequeuedForNewPod);
        Assert.Null(wakeupRoute.ActiveRunId);

        var run2 = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run2);
        Assert.Equal(taskId, run2!.AgentTaskId);
        Assert.NotEqual(run1.TaskRunId, run2.TaskRunId);
        Assert.NotEqual(run1.SandboxId, run2.SandboxId);
        Assert.Equal(run1.VolumeId, run2.VolumeId); // Same volume reused!

        await using (var runner2 = CreateRunnerClient(host.BaseUri, run2.TaskRunId, run2.SandboxId, run2.AuthToken))
        {
            await runner2.ConnectAndReportReadyAsync(cts.Token);

            var start2 = Assert.IsType<StartTaskCommand>(await runner2.Commands.ReadAsync(cts.Token));
            Assert.Equal("Follow-up waking up new pod", start2.Prompt);
            Assert.Equal("agy-conv-123", start2.ResumeSessionId);

            await runner2.SendStatusChangedAsync(RunStatus.VerifyingProxy, "Checking proxy", cts.Token);
            await runner2.SendStatusChangedAsync(RunStatus.PreparingWorkspace, "Preparing git", cts.Token);
            await runner2.SendStatusChangedAsync(RunStatus.Running, "Running mock 2", cts.Token);
            await runner2.SendAgentMessageAsync(Guid.NewGuid(), "Second pod reply", isFinal: true, cts.Token);
            await runner2.SendCompletedAsync(RunOutcome.Completed, summary: "Run 2 done", cancellationToken: cts.Token);
        }

        // 6. Verify full message and run history persisted in PostgreSQL.
        var expectedPvcName = SandboxResourceNames.PvcName(taskId);
        await using var verifyDb = await host.DbFactory.CreateDbContextAsync(cts.Token);
        var task = await verifyDb.AgentTasks.SingleAsync(t => t.Id == taskId, cts.Token);
        Assert.Equal(AgentTaskStatus.Completed, task.Status);
        Assert.Equal(expectedPvcName, task.VolumeId);
        Assert.Equal("agy-conv-123", task.HarnessSessionId);

        var runs = await verifyDb.TaskRuns.Where(r => r.TaskId == taskId).OrderBy(r => r.StartedAt).ToListAsync(cts.Token);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal(RunStatus.Completed, r.Status));
        Assert.All(runs, r => Assert.Equal(expectedPvcName, r.VolumeId));

        var messages = await verifyDb.TaskMessages.Where(m => m.TaskId == taskId).ToListAsync(cts.Token);
        Assert.Contains(messages, m => m.Kind == TaskMessageKind.UserMessage && m.Content == "Live message while running");
        Assert.Contains(messages, m => m.Kind == TaskMessageKind.UserMessage && m.Content == "Follow-up waking up new pod");
        Assert.Contains(messages, m => m.Kind == TaskMessageKind.AgentMessage && m.Content == "Reply to live message");
        Assert.Contains(messages, m => m.Kind == TaskMessageKind.AgentMessage && m.Content == "Second pod reply");
        Assert.Contains(messages, m => m.Kind == TaskMessageKind.Log && m.Content == "Handled live message");
        Assert.Contains(messages, m => m.Kind == TaskMessageKind.StatusChange);
    }

    [Fact]
    public async Task RunnerHub_RejectsInvalidToken_AndEnforcesEventIdempotencyAndSequence()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var host = await TestControlPlaneHost.StartAsync(connString);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var taskId = Guid.NewGuid();
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId,
                Title = "Security & Sequence Test",
                Prompt = "test",
                Status = AgentTaskStatus.Pending,
                RepositoryUrl = "https://example.invalid/repo.git",
                BranchName = "main",
                HarnessType = HarnessType.Mock
            });
            await db.SaveChangesAsync(cts.Token);
        }

        var dispatched = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(dispatched);

        // 1. Connecting with invalid, wrong-key, expired, or missing tokens must fail with HTTP 401.
        await using (var badClient = CreateRunnerClient(host.BaseUri, dispatched!.TaskRunId, dispatched.SandboxId, "invalid.jwt.token"))
        {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => badClient.ConnectAndReportReadyAsync(cts.Token));
            Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        }

        var wrongKeyService = new RunnerTokenService(
            Microsoft.Extensions.Options.Options.Create(new RunnerAuthOptions
            {
                SigningKey = "completely-different-signing-key-at-least-32-bytes!"
            }),
            NullLogger<RunnerTokenService>.Instance);
        var wrongKeyToken = wrongKeyService.IssueToken(dispatched.TaskRunId, taskId, dispatched.SandboxId);
        await using (var wrongKeyClient = CreateRunnerClient(host.BaseUri, dispatched.TaskRunId, dispatched.SandboxId, wrongKeyToken))
        {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => wrongKeyClient.ConnectAndReportReadyAsync(cts.Token));
            Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        }

        var expiredService = new RunnerTokenService(
            Microsoft.Extensions.Options.Options.Create(new RunnerAuthOptions
            {
                SigningKey = TestSigningKey,
                TokenTtlSeconds = 60
            }),
            NullLogger<RunnerTokenService>.Instance,
            timeProvider: new FixedTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-10)));
        var expiredToken = expiredService.IssueToken(dispatched.TaskRunId, taskId, dispatched.SandboxId);
        await using (var expiredClient = CreateRunnerClient(host.BaseUri, dispatched.TaskRunId, dispatched.SandboxId, expiredToken))
        {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => expiredClient.ConnectAndReportReadyAsync(cts.Token));
            Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        }

        using (var httpClient = new HttpClient { BaseAddress = host.BaseUri })
        {
            using var negotiateResp = await httpClient.PostAsync($"{ProtocolConstants.RunnerHubPath}/negotiate?negotiateVersion=1", content: null, cts.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, negotiateResp.StatusCode);
        }

        // 1b. Connecting with a valid JWT but mismatched pod (PodName) or tid (TaskId) must be rejected on the hub with Unauthorized.
        await using (var wrongPodClient = CreateRunnerClient(host.BaseUri, dispatched.TaskRunId, "spoofed-pod-name", dispatched.AuthToken))
        {
            var ex = await Assert.ThrowsAsync<RunnerProtocolException>(() => wrongPodClient.ConnectAndReportReadyAsync(cts.Token));
            Assert.Equal(EventRejectCode.Unauthorized, ex.RejectCode);
        }

        var wrongTaskIdToken = host.TokenService.IssueToken(dispatched.TaskRunId, Guid.NewGuid(), dispatched.SandboxId);
        await using (var wrongTaskIdClient = CreateRunnerClient(host.BaseUri, dispatched.TaskRunId, dispatched.SandboxId, wrongTaskIdToken))
        {
            var ex = await Assert.ThrowsAsync<RunnerProtocolException>(() => wrongTaskIdClient.ConnectAndReportReadyAsync(cts.Token));
            Assert.Equal(EventRejectCode.Unauthorized, ex.RejectCode);
        }

        // 2. Verify RunnerEventProcessor enforces sub/pod match, EventId idempotency, SequenceGap, SequenceConflict, and post-terminal rules.
        var jwtHandler = new JsonWebTokenHandler { MapInboundClaims = false };
        var validationResult = await jwtHandler.ValidateTokenAsync(dispatched.AuthToken, host.TokenService.CreateValidationParameters());
        Assert.True(validationResult.IsValid);
        Assert.True(RunnerTokenClaims.TryFromPrincipal(new ClaimsPrincipal(validationResult.ClaimsIdentity), out var claims));

        var wrongRunAck = await host.EventProcessor.ProcessEventAsync(
            claims!,
            new PodReadyEvent(Guid.NewGuid(), Guid.NewGuid(), 1, DateTimeOffset.UtcNow, dispatched.SandboxId, "1.0", ProtocolConstants.ProtocolVersion),
            cts.Token);
        Assert.False(wrongRunAck.Accepted);
        Assert.Equal(EventRejectCode.Unauthorized, wrongRunAck.RejectCode);

        var readyEventId = Guid.NewGuid();
        var readyEvt = new PodReadyEvent(readyEventId, dispatched.TaskRunId, 1, DateTimeOffset.UtcNow, dispatched.SandboxId, "1.0", ProtocolConstants.ProtocolVersion);

        var ack1 = await host.EventProcessor.ProcessEventAsync(claims!, readyEvt, cts.Token);
        Assert.True(ack1.Accepted);
        Assert.False(ack1.Duplicate);
        Assert.Equal(1, ack1.LastCommittedSequence);

        // Duplicate EventId -> Accepted=true, Duplicate=true.
        var dupAck = await host.EventProcessor.ProcessEventAsync(claims!, readyEvt, cts.Token);
        Assert.True(dupAck.Accepted);
        Assert.True(dupAck.Duplicate);

        // SequenceGap (seq=3 when last=1).
        var gapAck = await host.EventProcessor.ProcessEventAsync(
            claims!,
            new RunLogEvent(Guid.NewGuid(), dispatched.TaskRunId, 3, DateTimeOffset.UtcNow, RunLogLevel.Info, RunLogSource.Runner, "gap"),
            cts.Token);
        Assert.False(gapAck.Accepted);
        Assert.Equal(EventRejectCode.SequenceGap, gapAck.RejectCode);
        Assert.Equal(1, gapAck.LastCommittedSequence);

        // SequenceConflict (seq=1 with new EventId).
        var conflictAck = await host.EventProcessor.ProcessEventAsync(
            claims!,
            new RunLogEvent(Guid.NewGuid(), dispatched.TaskRunId, 1, DateTimeOffset.UtcNow, RunLogLevel.Info, RunLogSource.Runner, "conflict"),
            cts.Token);
        Assert.False(conflictAck.Accepted);
        Assert.Equal(EventRejectCode.SequenceConflict, conflictAck.RejectCode);

        // PayloadTooLarge (> 16 KiB log chunk).
        var hugeLogAck = await host.EventProcessor.ProcessEventAsync(
            claims!,
            new RunLogEvent(Guid.NewGuid(), dispatched.TaskRunId, 2, DateTimeOffset.UtcNow, RunLogLevel.Info, RunLogSource.Runner, new string('x', ProtocolConstants.MaxLogChunkBytes + 1)),
            cts.Token);
        Assert.False(hugeLogAck.Accepted);
        Assert.Equal(EventRejectCode.PayloadTooLarge, hugeLogAck.RejectCode);

        // ProtocolVersionMismatch.
        var badVerAck = await host.EventProcessor.ProcessEventAsync(
            claims!,
            new PodReadyEvent(Guid.NewGuid(), dispatched.TaskRunId, 2, DateTimeOffset.UtcNow, dispatched.SandboxId, "2.0", "2.0"),
            cts.Token);
        Assert.False(badVerAck.Accepted);
        Assert.Equal(EventRejectCode.ProtocolVersionMismatch, badVerAck.RejectCode);

        // InvalidTransition (terminal status via RunStatusChangedEvent).
        var badTransAck = await host.EventProcessor.ProcessEventAsync(
            claims!,
            new RunStatusChangedEvent(Guid.NewGuid(), dispatched.TaskRunId, 2, DateTimeOffset.UtcNow, RunStatus.Completed),
            cts.Token);
        Assert.False(badTransAck.Accepted);
        Assert.Equal(EventRejectCode.InvalidTransition, badTransAck.RejectCode);

        // HarnessSessionUpdatedEvent validation (blank or >256 chars rejected) & idempotency.
        var blankSessionAck = await host.EventProcessor.ProcessEventAsync(
            claims!,
            new HarnessSessionUpdatedEvent(Guid.NewGuid(), dispatched.TaskRunId, 2, DateTimeOffset.UtcNow, "   "),
            cts.Token);
        Assert.False(blankSessionAck.Accepted);

        var longSessionAck = await host.EventProcessor.ProcessEventAsync(
            claims!,
            new HarnessSessionUpdatedEvent(Guid.NewGuid(), dispatched.TaskRunId, 2, DateTimeOffset.UtcNow, new string('s', 257)),
            cts.Token);
        Assert.False(longSessionAck.Accepted);

        var sessionEvt = new HarnessSessionUpdatedEvent(Guid.NewGuid(), dispatched.TaskRunId, 2, DateTimeOffset.UtcNow, "conv-idempotent-1");
        var sessionAck1 = await host.EventProcessor.ProcessEventAsync(claims!, sessionEvt, cts.Token);
        Assert.True(sessionAck1.Accepted);
        Assert.False(sessionAck1.Duplicate);
        Assert.Equal(2, sessionAck1.LastCommittedSequence);

        var sessionAckDup = await host.EventProcessor.ProcessEventAsync(claims!, sessionEvt, cts.Token);
        Assert.True(sessionAckDup.Accepted);
        Assert.True(sessionAckDup.Duplicate);

        // Post-completion behavior without token revocation: duplicate EventId is still accepted, new events get RunAlreadyTerminal.
        var completedEvt = new RunCompletedEvent(Guid.NewGuid(), dispatched.TaskRunId, 3, DateTimeOffset.UtcNow, RunOutcome.Failed, ErrorCode: "TEST_FAIL");
        var completedAck = await host.EventProcessor.ProcessEventAsync(claims!, completedEvt, cts.Token);
        Assert.True(completedAck.Accepted);

        var dupCompletedAck = await host.EventProcessor.ProcessEventAsync(claims!, completedEvt, cts.Token);
        Assert.True(dupCompletedAck.Accepted);
        Assert.True(dupCompletedAck.Duplicate);

        var afterTerminalAck = await host.EventProcessor.ProcessEventAsync(
            claims!,
            new RunLogEvent(Guid.NewGuid(), dispatched.TaskRunId, 4, DateTimeOffset.UtcNow, RunLogLevel.Info, RunLogSource.Runner, "late log"),
            cts.Token);
        Assert.False(afterTerminalAck.Accepted);
        Assert.Equal(EventRejectCode.RunAlreadyTerminal, afterTerminalAck.RejectCode);
    }

    [Fact]
    public async Task Messaging_MultipleMessagesWhilePending_AppendsPromptAndAuthCodeNeverPersisted()
    {
        var connString = await postgres.CreateDatabaseAsync();
        await using var host = await TestControlPlaneHost.StartAsync(connString);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var taskId = Guid.NewGuid();
        await using (var db = await host.DbFactory.CreateDbContextAsync(cts.Token))
        {
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId,
                Title = "Pending Append + Auth Hygiene",
                Prompt = "Initial instruction",
                Status = AgentTaskStatus.Pending,
                RepositoryUrl = "https://example.invalid/repo.git",
                BranchName = "main",
                HarnessType = HarnessType.Mock
            });
            await db.SaveChangesAsync(cts.Token);
        }

        // Sending a message while still Pending must append to Prompt instead of overwriting.
        var r1 = await host.Messaging.SendUserMessageAsync(taskId, "Extra detail", cts.Token);
        Assert.True(r1.RequeuedForNewPod);

        var run = await host.Dispatcher.DispatchOnceAsync(cts.Token);
        Assert.NotNull(run);

        await using (var runner = CreateRunnerClient(host.BaseUri, run!.TaskRunId, run.SandboxId, run.AuthToken))
        {
            await runner.ConnectAndReportReadyAsync(cts.Token);
            var start = Assert.IsType<StartTaskCommand>(await runner.Commands.ReadAsync(cts.Token));
            Assert.Equal(run.TaskRunId, start.CommandId);
            Assert.Contains("Initial instruction", start.Prompt);
            Assert.Contains("Extra detail", start.Prompt);

            // Replaying a duplicate PodReadyEvent while still in Starting re-issues StartTaskCommand
            // with deterministic CommandId = run.Id, which PodRunner safely deduplicates.
            var runnerClaims = new RunnerTokenClaims(run.TaskRunId, taskId, run.SandboxId);
            Guid readyEventId;
            await using (var readyDb = await host.DbFactory.CreateDbContextAsync(cts.Token))
            {
                readyEventId = await readyDb.TaskMessages
                    .Where(m => m.RunId == run.TaskRunId && m.Sequence == 1)
                    .Select(m => m.EventId!.Value)
                    .SingleAsync(cts.Token);
            }

            var dupReadyAck = await host.EventProcessor.ProcessEventAsync(
                runnerClaims,
                new PodReadyEvent(readyEventId, run.TaskRunId, 1, DateTimeOffset.UtcNow, run.SandboxId, "1.0", ProtocolConstants.ProtocolVersion),
                cts.Token);
            Assert.True(dupReadyAck.Accepted);
            Assert.True(dupReadyAck.Duplicate);

            await runner.SendStatusChangedAsync(RunStatus.VerifyingProxy, "ok", cts.Token);
            await runner.SendStatusChangedAsync(RunStatus.PreparingWorkspace, "ok", cts.Token);
            await runner.SendStatusChangedAsync(RunStatus.Running, "ok", cts.Token);
            await runner.SendStatusChangedAsync(RunStatus.WaitingForAuth, "auth", cts.Token);

            var reqId = Guid.NewGuid();
            await runner.RequestAuthAsync(reqId, "https://auth.example.invalid/device", cancellationToken: cts.Token);

            // Wait until the asynchronous flush loop has committed WaitingForAuth to PostgreSQL.
            while (true)
            {
                await using var checkDb = await host.DbFactory.CreateDbContextAsync(cts.Token);
                var currentStatus = await checkDb.TaskRuns
                    .Where(r => r.Id == run.TaskRunId)
                    .Select(r => r.Status)
                    .SingleAsync(cts.Token);
                if (currentStatus == RunStatus.WaitingForAuth)
                {
                    break;
                }

                await Task.Delay(20, cts.Token);
            }

            const string secretCode = "TOP-SECRET-AUTH-CODE-777";
            var submitted = await host.Messaging.SubmitAuthCodeAsync(taskId, reqId, secretCode, cts.Token);
            Assert.True(submitted);

            var authCmd = Assert.IsType<AuthCodeCommand>(await runner.Commands.ReadAsync(cts.Token));
            Assert.Equal(secretCode, authCmd.Code);

            // Heartbeat reports CancelRequested=false before cancellation.
            var heartbeatBeforeCancel = await host.EventProcessor.ProcessHeartbeatAsync(
                runnerClaims,
                new HeartbeatMessage(run.TaskRunId, RunStatus.WaitingForAuth, 5, DateTimeOffset.UtcNow),
                cts.Token);
            Assert.False(heartbeatBeforeCancel.CancelRequested);

            // Cancel active run -> CancelTaskCommand delivered + Heartbeat reports CancelRequested from DB status.
            Assert.True(await host.Messaging.CancelTaskAsync(taskId, "Stop test", cts.Token));
            var cancelCmd = Assert.IsType<CancelTaskCommand>(await runner.Commands.ReadAsync(cts.Token));
            Assert.Equal("Stop test", cancelCmd.Reason);

            var heartbeatWhileCancelling = await host.EventProcessor.ProcessHeartbeatAsync(
                runnerClaims,
                new HeartbeatMessage(run.TaskRunId, RunStatus.WaitingForAuth, 5, DateTimeOffset.UtcNow),
                cts.Token);
            Assert.True(heartbeatWhileCancelling.CancelRequested);

            await runner.SendStatusChangedAsync(RunStatus.Cancelling, "Stopping", cts.Token);
            await runner.SendCompletedAsync(RunOutcome.Cancelled, summary: "Stopped", cancellationToken: cts.Token);

            var heartbeatAfterCancelled = await host.EventProcessor.ProcessHeartbeatAsync(
                runnerClaims,
                new HeartbeatMessage(run.TaskRunId, RunStatus.Cancelled, 7, DateTimeOffset.UtcNow),
                cts.Token);
            Assert.True(heartbeatAfterCancelled.CancelRequested);
        }

        // Verify AuthCode was NEVER persisted in TaskMessages.
        await using var verifyDb = await host.DbFactory.CreateDbContextAsync(cts.Token);
        var allMessages = await verifyDb.TaskMessages.Where(m => m.TaskId == taskId).ToListAsync(cts.Token);
        Assert.DoesNotContain(allMessages, m => m.Content.Contains("TOP-SECRET-AUTH-CODE-777", StringComparison.Ordinal));
        Assert.DoesNotContain(allMessages, m => m.MetadataJson is not null && m.MetadataJson.Contains("TOP-SECRET-AUTH-CODE-777", StringComparison.Ordinal));
    }

    private static RunnerChannelClient CreateRunnerClient(Uri baseUri, Guid runId, string podName, string token) =>
        new(
            new RunnerChannelOptions
            {
                ControlPlaneUrl = baseUri,
                RunId = runId,
                PodName = podName,
                AuthToken = token,
                HeartbeatInterval = TimeSpan.FromSeconds(30)
            },
            NullLogger<RunnerChannelClient>.Instance);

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
        public ITaskMessagingService Messaging => _app.Services.GetRequiredService<ITaskMessagingService>();
        public RecordingSandboxOrchestrator Orchestrator => _app.Services.GetRequiredService<RecordingSandboxOrchestrator>();
        public IRunnerTokenService TokenService => _app.Services.GetRequiredService<IRunnerTokenService>();
        public RunnerEventProcessor EventProcessor => _app.Services.GetRequiredService<RunnerEventProcessor>();

        public static async Task<TestControlPlaneHost> StartAsync(
            string connectionString,
            Action<ProxyOptions>? configureProxy = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddSingleton<IDbContextFactory<ControlPlaneDbContext>>(new RetryDbContextFactory(connectionString));
            builder.Services.AddSingleton<IUnitOfWorkFactory<IControlPlaneUnitOfWork>, ControlPlaneUnitOfWorkFactory>();
            builder.Services.AddSingleton<ControlPlaneDatabaseMigrator>();
            builder.Services.AddSingleton<ITaskQueueService, PostgresTaskQueueService>();
            builder.Services.AddSingleton<LocalMockSandboxOrchestrator>();
            builder.Services.AddSingleton<RecordingSandboxOrchestrator>();
            builder.Services.AddSingleton<ISandboxOrchestrator>(sp => sp.GetRequiredService<RecordingSandboxOrchestrator>());

            builder.Services.Configure<RunnerAuthOptions>(o => o.SigningKey = TestSigningKey);
            builder.Services.Configure<TaskDispatcherOptions>(o => o.Enabled = false);
            if (configureProxy is not null)
            {
                builder.Services.Configure(configureProxy);
            }

            builder.Services.AddRunnerAuthentication();
            builder.Services.AddSingleton<IRunnerCommandDispatcher, RunnerConnectionRegistry>();
            builder.Services.AddSingleton<RunnerEventProcessor>();
            builder.Services.AddSingleton<ITaskMessagingService, TaskMessagingService>();
            builder.Services.AddSingleton<ISandboxService, SandboxService>();
            builder.Services.AddSingleton<TaskDispatcher>();

            builder.Services
                .AddSignalR(o => o.MaximumReceiveMessageSize = ProtocolConstants.MaxMessageSizeBytes)
                .AddJsonProtocol(o => ProtocolJson.Configure(o.PayloadSerializerOptions));

            var app = builder.Build();
            await app.Services.GetRequiredService<ControlPlaneDatabaseMigrator>().MigrateAsync();

            app.UseAuthentication();
            app.UseAuthorization();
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

    private sealed class RecordingSandboxOrchestrator(LocalMockSandboxOrchestrator inner) : ISandboxOrchestrator
    {
        public SandboxLaunchSpec? LastLaunchSpec { get; private set; }

        public Task<StartedSandbox> StartSandboxAsync(SandboxLaunchSpec spec, CancellationToken cancellationToken = default)
        {
            LastLaunchSpec = spec;
            return inner.StartSandboxAsync(spec, cancellationToken);
        }

        public Task CleanupRunAsync(Guid runId, string? sandboxId = null, CancellationToken cancellationToken = default) =>
            inner.CleanupRunAsync(runId, sandboxId, cancellationToken);

        public Task<IReadOnlyList<SandboxObservedState>> ListManagedSandboxesAsync(CancellationToken cancellationToken = default) =>
            inner.ListManagedSandboxesAsync(cancellationToken);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
