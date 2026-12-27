using System.Net;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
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
    public async Task Reconciler_MarksOomKilledAndMissingAndZombieRunsAndCleansOrphans()
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new RetryDbContextFactory(connString);
        await new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance).MigrateAndSeedAsync();

        var now = DateTimeOffset.UtcNow;
        var oomTaskId = Guid.NewGuid();
        var oomRunId = Guid.NewGuid();
        var missingTaskId = Guid.NewGuid();
        var missingRunId = Guid.NewGuid();
        var zombieTaskId = Guid.NewGuid();
        var zombieRunId = Guid.NewGuid();
        var completedTaskId = Guid.NewGuid();
        var completedRunId = Guid.NewGuid();

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.AgentTasks.AddRange(
                CreateTask(oomTaskId, AgentTaskStatus.Running, "pvc-oom"),
                CreateTask(missingTaskId, AgentTaskStatus.Running, "pvc-missing"),
                CreateTask(zombieTaskId, AgentTaskStatus.Running, "pvc-zombie"),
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
                    Status = RunStatus.Running,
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
                    LastHeartbeatAt = now.AddMinutes(-3) // > 90s ZombieTimeout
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

        var fakeOrchestrator = new StubOrchestrator([
            new SandboxPodObservedState(
                SandboxResourceNames.PodName(oomRunId),
                oomRunId,
                oomTaskId,
                "pvc-oom",
                Phase: "Failed",
                TerminationReason: "OOMKilled",
                ExitCode: 137,
                IsDeleting: false),
            new SandboxPodObservedState(
                SandboxResourceNames.PodName(zombieRunId),
                zombieRunId,
                zombieTaskId,
                "pvc-zombie",
                Phase: "Running",
                TerminationReason: null,
                ExitCode: null,
                IsDeleting: false),
            new SandboxPodObservedState(
                SandboxResourceNames.PodName(completedRunId),
                completedRunId,
                completedTaskId,
                "pvc-done",
                Phase: "Succeeded",
                TerminationReason: "Completed",
                ExitCode: 0,
                IsDeleting: false)
        ]);

        var options = Options.Create(new SandboxOrchestrationOptions());
        var reconciler = new SandboxReconciler(
            factory,
            fakeOrchestrator,
            options,
            NullLogger<SandboxReconciler>.Instance);

        var summary = await reconciler.ReconcileOnceAsync();

        Assert.Equal(3, summary.ReconciledRuns);
        Assert.Equal(1, summary.CleanedOrphanPods);
        Assert.Contains(oomRunId, fakeOrchestrator.CleanedRunIds);
        Assert.Contains(missingRunId, fakeOrchestrator.CleanedRunIds);
        Assert.Contains(zombieRunId, fakeOrchestrator.CleanedRunIds);
        Assert.Contains(completedRunId, fakeOrchestrator.CleanedRunIds);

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
        Assert.Equal(AgentTaskStatus.Failed, zombieRun.Task!.Status);
    }

    [Fact]
    public async Task KubernetesOrchestrator_LiveMinikube_CreatesPodPvcSecretAndCleansPodSecretKeepingPvc()
    {
        if (!TryBuildMinikubeClient(out var k8sClient))
        {
            // Skip gracefully in CI/environments without the local Minikube agents-platform context.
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

                // Verify Pod, Secret, and PVC exist in agent-sandboxes.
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

                // Cleanup must remove Pod and Secret while keeping PVC intact.
                await orchestrator.CleanupRunAsync(runId, started.PodName);

                var pvcAfterCleanup = await k8sClient.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(started.PvcName, "agent-sandboxes");
                Assert.NotNull(pvcAfterCleanup);

                await AssertNotFoundAsync(() =>
                    k8sClient.CoreV1.ReadNamespacedSecretAsync(started.SecretName, "agent-sandboxes"));
            }
            finally
            {
                if (started is not null)
                {
                    await orchestrator.CleanupRunAsync(runId, started.PodName);
                    try
                    {
                        await k8sClient.CoreV1.DeleteNamespacedPersistentVolumeClaimAsync(started.PvcName, "agent-sandboxes");
                    }
                    catch
                    {
                        // Best-effort cleanup of test PVC.
                    }
                }
            }
        }
    }

    private static bool TryBuildMinikubeClient(out Kubernetes client)
    {
        try
        {
            var config = KubernetesClientConfiguration.BuildConfigFromConfigFile(currentContext: "agents-platform");
            client = new Kubernetes(config);
            // Quick connectivity check.
            client.CoreV1.ReadNamespace("agent-sandboxes");
            return true;
        }
        catch
        {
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

    private sealed class StubOrchestrator(IReadOnlyList<SandboxPodObservedState> pods) : ISandboxOrchestrator
    {
        public List<Guid> CleanedRunIds { get; } = [];

        public Task<StartedSandbox> StartSandboxAsync(StartSandboxRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CleanupRunAsync(Guid runId, string? podName = null, CancellationToken cancellationToken = default)
        {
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
