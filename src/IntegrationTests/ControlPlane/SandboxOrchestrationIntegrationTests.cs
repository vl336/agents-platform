using System.Net;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.Orchestration;
using k8s;
using k8s.Autorest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace IntegrationTests.ControlPlane;

public sealed class SandboxOrchestrationIntegrationTests(PostgresContainerFixture postgres)
    : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    public async Task Reconciler_HandlesOomMissingZombieWaitingForUserCancellingConfigErrorAndOrphans()
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new RetryDbContextFactory(connString);
        await new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance).MigrateAndSeedAsync();

        var now = new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);

        var oomTaskId = Guid.NewGuid();
        var oomRunId = Guid.NewGuid();
        var missingTaskId = Guid.NewGuid();
        var missingRunId = Guid.NewGuid();
        var zombieTaskId = Guid.NewGuid();
        var zombieRunId = Guid.NewGuid();
        var cancellingTaskId = Guid.NewGuid();
        var cancellingRunId = Guid.NewGuid();
        var configErrTaskId = Guid.NewGuid();
        var configErrRunId = Guid.NewGuid();
        var freshTaskId = Guid.NewGuid();
        var freshRunId = Guid.NewGuid();
        var completedTaskId = Guid.NewGuid();
        var completedRunId = Guid.NewGuid();

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.AgentTasks.AddRange(
                CreateTask(oomTaskId, AgentTaskStatus.Running, "pvc-oom"),
                CreateTask(missingTaskId, AgentTaskStatus.WaitingForUser, "pvc-missing"),
                CreateTask(zombieTaskId, AgentTaskStatus.Running, "pvc-zombie"),
                CreateTask(cancellingTaskId, AgentTaskStatus.Running, "pvc-cancelling"),
                CreateTask(configErrTaskId, AgentTaskStatus.Running, "pvc-cfgerr"),
                CreateTask(freshTaskId, AgentTaskStatus.Running, "pvc-fresh"),
                CreateTask(completedTaskId, AgentTaskStatus.Completed, "pvc-done"));

            db.TaskRuns.AddRange(
                new TaskRun
                {
                    Id = oomRunId,
                    TaskId = oomTaskId,
                    PodName = SandboxResourceNames.PodName(oomRunId),
                    PvcName = "pvc-oom",
                    ProxyProfile = "default",
                    Status = RunStatus.Running,
                    StartedAt = now.AddMinutes(-2),
                    LastHeartbeatAt = now.AddSeconds(-10)
                },
                new TaskRun
                {
                    Id = missingRunId,
                    TaskId = missingTaskId,
                    PodName = SandboxResourceNames.PodName(missingRunId),
                    PvcName = "pvc-missing",
                    ProxyProfile = "default",
                    Status = RunStatus.WaitingForAuth,
                    StartedAt = now.AddMinutes(-2),
                    LastHeartbeatAt = now.AddSeconds(-10)
                },
                new TaskRun
                {
                    Id = zombieRunId,
                    TaskId = zombieTaskId,
                    PodName = SandboxResourceNames.PodName(zombieRunId),
                    PvcName = "pvc-zombie",
                    ProxyProfile = "default",
                    Status = RunStatus.Running,
                    StartedAt = now.AddMinutes(-5),
                    LastHeartbeatAt = now.AddMinutes(-3)
                },
                new TaskRun
                {
                    Id = cancellingRunId,
                    TaskId = cancellingTaskId,
                    PodName = SandboxResourceNames.PodName(cancellingRunId),
                    PvcName = "pvc-cancelling",
                    ProxyProfile = "default",
                    Status = RunStatus.Cancelling,
                    StartedAt = now.AddMinutes(-2)
                },
                new TaskRun
                {
                    Id = configErrRunId,
                    TaskId = configErrTaskId,
                    PodName = SandboxResourceNames.PodName(configErrRunId),
                    PvcName = "pvc-cfgerr",
                    ProxyProfile = "default",
                    Status = RunStatus.Starting,
                    StartedAt = now.AddSeconds(-20)
                },
                new TaskRun
                {
                    // Freshly started run whose pod isn't listed yet -> must be spared by MissingPodGracePeriod.
                    Id = freshRunId,
                    TaskId = freshTaskId,
                    PodName = SandboxResourceNames.PodName(freshRunId),
                    PvcName = "pvc-fresh",
                    ProxyProfile = "default",
                    Status = RunStatus.Starting,
                    StartedAt = now.AddSeconds(-5)
                },
                new TaskRun
                {
                    Id = completedRunId,
                    TaskId = completedTaskId,
                    PodName = SandboxResourceNames.PodName(completedRunId),
                    PvcName = "pvc-done",
                    ProxyProfile = "default",
                    Status = RunStatus.Completed,
                    Outcome = RunOutcome.Completed,
                    StartedAt = now.AddMinutes(-10),
                    CompletedAt = now.AddMinutes(-8)
                });

            await db.SaveChangesAsync();
        }

        var fakeOrchestrator = new StubOrchestrator(
            [
                new SandboxPodObservedState(
                    SandboxResourceNames.PodName(oomRunId),
                    oomRunId,
                    oomTaskId,
                    "pvc-oom",
                    Phase: "Failed",
                    TerminationReason: "OOMKilled",
                    ExitCode: 137,
                    IsDeleting: false,
                    CreatedAt: now.AddMinutes(-2)),
                new SandboxPodObservedState(
                    SandboxResourceNames.PodName(zombieRunId),
                    zombieRunId,
                    zombieTaskId,
                    "pvc-zombie",
                    Phase: "Running",
                    TerminationReason: null,
                    ExitCode: null,
                    IsDeleting: false,
                    CreatedAt: now.AddMinutes(-5)),
                new SandboxPodObservedState(
                    SandboxResourceNames.PodName(configErrRunId),
                    configErrRunId,
                    configErrTaskId,
                    "pvc-cfgerr",
                    Phase: "Pending",
                    TerminationReason: null,
                    ExitCode: null,
                    IsDeleting: false,
                    CreatedAt: now.AddSeconds(-20),
                    WaitingReason: "CreateContainerConfigError",
                    WaitingMessage: "secret missing"),
                new SandboxPodObservedState(
                    SandboxResourceNames.PodName(completedRunId),
                    completedRunId,
                    completedTaskId,
                    "pvc-done",
                    Phase: "Succeeded",
                    TerminationReason: "Completed",
                    ExitCode: 0,
                    IsDeleting: false,
                    CreatedAt: now.AddMinutes(-10)),
                new SandboxPodObservedState(
                    // Brand-new unmanaged pod within OrphanPodGracePeriod -> must NOT be deleted yet.
                    "agent-run-brandnew",
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    "pvc-brandnew",
                    Phase: "Pending",
                    TerminationReason: null,
                    ExitCode: null,
                    IsDeleting: false,
                    CreatedAt: now.AddSeconds(-5))
            ],
            // Simulate a cleanup error on one run to verify error isolation across the batch.
            failingCleanupRunId: oomRunId);

        var options = Options.Create(new SandboxOrchestrationOptions());
        var reconciler = new SandboxReconciler(
            new ControlPlaneUnitOfWorkFactory(factory),
            fakeOrchestrator,
            options,
            NullLogger<SandboxReconciler>.Instance,
            clock);

        var summary = await reconciler.ReconcileOnceAsync();

        Assert.Equal(5, summary.ReconciledRuns);
        Assert.Equal(1, summary.CleanedOrphanPods);
        Assert.Contains(missingRunId, fakeOrchestrator.CleanedRunIds);
        Assert.Contains(zombieRunId, fakeOrchestrator.CleanedRunIds);
        Assert.Contains(cancellingRunId, fakeOrchestrator.CleanedRunIds);
        Assert.Contains(configErrRunId, fakeOrchestrator.CleanedRunIds);
        Assert.Contains(completedRunId, fakeOrchestrator.CleanedRunIds);
        Assert.DoesNotContain(freshRunId, fakeOrchestrator.CleanedRunIds);

        await using var verifyDb = await factory.CreateDbContextAsync();

        var oomRun = await verifyDb.TaskRuns.Include(r => r.Task).SingleAsync(r => r.Id == oomRunId);
        Assert.Equal(RunStatus.Failed, oomRun.Status);
        Assert.Equal("OOMKilled", oomRun.ErrorCode);
        Assert.Equal(AgentTaskStatus.Failed, oomRun.Task!.Status);

        var missingRun = await verifyDb.TaskRuns.Include(r => r.Task).SingleAsync(r => r.Id == missingRunId);
        Assert.Equal(RunStatus.Failed, missingRun.Status);
        Assert.Equal("POD_MISSING", missingRun.ErrorCode);
        Assert.Equal(AgentTaskStatus.Failed, missingRun.Task!.Status);

        var zombieRun = await verifyDb.TaskRuns.Include(r => r.Task).SingleAsync(r => r.Id == zombieRunId);
        Assert.Equal(RunStatus.TimedOut, zombieRun.Status);
        Assert.Equal("HEARTBEAT_TIMEOUT", zombieRun.ErrorCode);

        var cancellingRun = await verifyDb.TaskRuns.Include(r => r.Task).SingleAsync(r => r.Id == cancellingRunId);
        Assert.Equal(RunStatus.Cancelled, cancellingRun.Status);
        Assert.Equal(RunOutcome.Cancelled, cancellingRun.Outcome);
        Assert.Equal(AgentTaskStatus.Cancelled, cancellingRun.Task!.Status);

        var configErrRun = await verifyDb.TaskRuns.Include(r => r.Task).SingleAsync(r => r.Id == configErrRunId);
        Assert.Equal(RunStatus.Failed, configErrRun.Status);
        Assert.Equal("CreateContainerConfigError", configErrRun.ErrorCode);

        var freshRun = await verifyDb.TaskRuns.SingleAsync(r => r.Id == freshRunId);
        Assert.Equal(RunStatus.Starting, freshRun.Status);
    }

    [Fact]
    public async Task KubernetesOrchestrator_LiveMinikube_CreatesPodPvcSecretAndCleansPodSecretKeepingPvc()
    {
        if (!TryBuildMinikubeClient(out var k8sClient))
        {
            return;
        }

        using (k8sClient)
        {
            var taskId = Guid.NewGuid();
            var runId = Guid.NewGuid();
            var options = Options.Create(new SandboxOrchestrationOptions
            {
                Mode = "Kubernetes",
                Namespace = "agent-sandboxes",
                BaseRunnerImage = "agents-platform/pod-runner-base:local",
                ImagePullPolicy = "Never",
                PvcSize = "100Mi",
                PvcReleaseTimeout = TimeSpan.FromSeconds(30)
            });

            var orchestrator = new KubernetesSandboxOrchestrator(
                k8sClient,
                options,
                NullLogger<KubernetesSandboxOrchestrator>.Instance);

            StartedSandbox? started = null;
            try
            {
                started = await orchestrator.StartSandboxAsync(new StartSandboxRequest(
                    TaskId: taskId,
                    RunId: runId,
                    ExistingPvcName: null,
                    ProxyProfile: "default",
                    ProxyPort: 10801,
                    HarnessType: HarnessType.Mock,
                    AuthToken: "t32-live-smoke-token"));

                var pod = await k8sClient.CoreV1.ReadNamespacedPodAsync(started.PodName, "agent-sandboxes");
                Assert.False(pod.Spec.AutomountServiceAccountToken);
                Assert.True(pod.Spec.SecurityContext.RunAsNonRoot);
                Assert.Equal(10001L, pod.Spec.SecurityContext.FsGroup);

                var secret = await k8sClient.CoreV1.ReadNamespacedSecretAsync(started.SecretName, "agent-sandboxes");
                Assert.NotNull(secret);

                var pvc = await k8sClient.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(started.PvcName, "agent-sandboxes");
                Assert.NotNull(pvc);

                var managed = await orchestrator.ListManagedPodsAsync();
                Assert.Contains(managed, p => p.PodName == started.PodName && p.RunId == runId);

                await orchestrator.CleanupRunAsync(runId, started.PodName);

                var pvcAfterCleanup = await k8sClient.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(started.PvcName, "agent-sandboxes");
                Assert.NotNull(pvcAfterCleanup);

                await AssertNotFoundAsync(() =>
                    k8sClient.CoreV1.ReadNamespacedSecretAsync(started.SecretName, "agent-sandboxes"));

                // Verify Pod is either NotFound or marked for deletion (terminating).
                try
                {
                    var podAfter = await k8sClient.CoreV1.ReadNamespacedPodAsync(started.PodName, "agent-sandboxes");
                    Assert.NotNull(podAfter.Metadata.DeletionTimestamp);
                }
                catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
                {
                    // Already gone.
                }
            }
            finally
            {
                if (started is not null)
                {
                    try { await orchestrator.CleanupRunAsync(runId, started.PodName); } catch { }
                    try { await k8sClient.CoreV1.DeleteNamespacedPersistentVolumeClaimAsync(started.PvcName, "agent-sandboxes"); } catch { }
                }
            }
        }
    }

    private static bool TryBuildMinikubeClient(out Kubernetes client)
    {
        Kubernetes? candidate = null;
        try
        {
            var config = KubernetesClientConfiguration.BuildConfigFromConfigFile(currentContext: "agents-platform");
            candidate = new Kubernetes(config);
            candidate.CoreV1.ReadNamespace("agent-sandboxes");
            client = candidate;
            return true;
        }
        catch
        {
            candidate?.Dispose();
            client = null!;
            return false;
        }
    }

    private static async Task AssertNotFoundAsync(Func<Task> action)
    {
        var ex = await Assert.ThrowsAsync<HttpOperationException>(action);
        Assert.Equal(HttpStatusCode.NotFound, ex.Response.StatusCode);
    }

    private static AgentTask CreateTask(Guid id, AgentTaskStatus status, string pvcName) =>
        new()
        {
            Id = id,
            Title = $"Task {id:N}",
            Prompt = "prompt",
            Status = status,
            RepositoryUrl = "https://example.invalid/repo.git",
            BranchName = "main",
            PvcName = pvcName,
            ProxyProfile = "default",
            HarnessType = HarnessType.Mock
        };

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubOrchestrator(
        IReadOnlyList<SandboxPodObservedState> pods,
        Guid? failingCleanupRunId = null) : ISandboxOrchestrator
    {
        public List<Guid> CleanedRunIds { get; } = [];

        public Task<StartedSandbox> StartSandboxAsync(StartSandboxRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CleanupRunAsync(Guid runId, string? podName = null, CancellationToken cancellationToken = default)
        {
            if (failingCleanupRunId == runId)
            {
                throw new InvalidOperationException("Simulated K8s delete error");
            }

            CleanedRunIds.Add(runId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SandboxPodObservedState>> ListManagedPodsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(pods);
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
