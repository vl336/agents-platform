using ControlPlane.Data.Entities;
using ControlPlane.Data.Repositories;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using ControlPlane.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public class SandboxServiceTests
{
    [Fact]
    public async Task StartAsync_PersistsSandboxNamesBeforeStartingOrchestrator_AndIssuesToken()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events);
        var tokenService = new FakeRunnerTokenService();
        var service = CreateService(uow, orchestrator, tokenService);

        var (task, run) = CreateTaskAndRun(existingPvcName: null);
        var expectedPvc = SandboxResourceNames.PvcName(task.Id);
        var expectedPod = SandboxResourceNames.PodName(run.Id);

        var session = await service.StartAsync(task, run);

        Assert.Equal(["persist-pvc", "persist-run", "start-orchestrator"], events);
        Assert.Equal(task.Id, session.TaskId);
        Assert.Equal(run.Id, session.RunId);
        Assert.Equal(expectedPod, session.SandboxId);
        Assert.Equal(expectedPvc, session.VolumeId);
        Assert.Equal($"tok:{run.Id}:{task.Id}:{expectedPod}", session.AuthToken);

        Assert.NotNull(orchestrator.LastStartRequest);
        Assert.Equal(expectedPvc, orchestrator.LastStartRequest!.ExistingVolumeId);
        Assert.Equal("proxy.local", orchestrator.LastStartRequest.ProxyHost);
        Assert.Equal(1080, orchestrator.LastStartRequest.ProxyPort);
    }

    [Fact]
    public async Task StartAsync_ReusesExistingTaskPvcName()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events);
        var service = CreateService(uow, orchestrator, new FakeRunnerTokenService());

        var (task, run) = CreateTaskAndRun(existingPvcName: "  agent-pvc-existing  ");

        await service.StartAsync(task, run);

        Assert.Equal("agent-pvc-existing", orchestrator.LastStartRequest!.ExistingVolumeId);
        Assert.Equal("agent-pvc-existing", Assert.Single(uow.AgentTaskRepo.PvcUpdates).PvcName);
    }

    [Fact]
    public async Task StartAsync_WhenOrchestratorReturnsDifferentNames_UpdatesPersistedNames()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events)
        {
            OverrideStarted = new StartedSandbox(SandboxId: "custom-pod", VolumeId: "custom-pvc", SecretName: "custom-secret")
        };
        var service = CreateService(uow, orchestrator, new FakeRunnerTokenService());

        var (task, run) = CreateTaskAndRun(existingPvcName: null);

        var session = await service.StartAsync(task, run);

        Assert.Equal("custom-pod", session.SandboxId);
        Assert.Equal("custom-pvc", session.VolumeId);
        Assert.Equal(2, uow.AgentTaskRepo.PvcUpdates.Count);
        Assert.Equal("custom-pvc", uow.AgentTaskRepo.PvcUpdates[^1].PvcName);
        Assert.Equal(2, uow.TaskRunRepo.SandboxNameUpdates.Count);
        Assert.Equal(("custom-pod", "custom-pvc"), (uow.TaskRunRepo.SandboxNameUpdates[^1].PodName, uow.TaskRunRepo.SandboxNameUpdates[^1].PvcName));
    }

    [Fact]
    public async Task StartAsync_WhenRunBelongsToDifferentTask_ThrowsArgumentException()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events);
        var service = CreateService(uow, orchestrator, new FakeRunnerTokenService());

        var (task, run) = CreateTaskAndRun(existingPvcName: null);
        run.TaskId = Guid.NewGuid();

        await Assert.ThrowsAsync<ArgumentException>(() => service.StartAsync(task, run));
        Assert.Empty(events);
    }

    [Fact]
    public async Task StartAsync_ForwardsScopedGitHubToken_AndRedactsSecretsInSessionToString()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events);
        var gitHubOptions = new GitHubSandboxTokenOptions
        {
            RepositorySandboxTokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["org/repo"] = "ghp_super_secret_token"
            }
        };
        var service = CreateService(uow, orchestrator, new FakeRunnerTokenService(), gitHubOptions: gitHubOptions);

        var (task, run) = CreateTaskAndRun(existingPvcName: null, repositoryUrl: "https://github.com/org/repo.git");

        var session = await service.StartAsync(task, run);

        Assert.True(session.HasGitHubToken);
        Assert.Equal("ghp_super_secret_token", orchestrator.LastStartRequest!.GitHubToken);

        var rendered = session.ToString();
        Assert.Contains("AuthToken = [REDACTED]", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(session.AuthToken, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_super_secret_token", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopAsync_ClosesRunnerConnectionAndCleansUpRunInOrchestrator()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events);
        var connectionRegistry = new RunnerConnectionRegistry(
            new NullHubContext(),
            NullLogger<RunnerConnectionRegistry>.Instance);
        var service = CreateService(uow, orchestrator, new FakeRunnerTokenService(), connectionRegistry);
        var runId = Guid.NewGuid();

        var aborted = false;
        connectionRegistry.RegisterConnection(runId, "conn-1", () => aborted = true);

        await service.StopAsync(runId);

        Assert.True(aborted);
        var enqueuedAfterClose = await connectionRegistry.EnqueueAndSendAsync(
            runId,
            new CancelTaskCommand(Guid.NewGuid(), runId, "test", DateTimeOffset.UtcNow));
        Assert.False(enqueuedAfterClose);

        var cleanup = Assert.Single(orchestrator.CleanupCalls);
        Assert.Equal(runId, cleanup.RunId);
        Assert.Equal(SandboxResourceNames.PodName(runId), cleanup.SandboxId);
    }

    private static SandboxService CreateService(
        RecordingUnitOfWork uow,
        ISandboxOrchestrator orchestrator,
        IRunnerTokenService tokenService,
        RunnerConnectionRegistry? connectionRegistry = null,
        GitHubSandboxTokenOptions? gitHubOptions = null) =>
        new(
            new FakeUnitOfWorkFactory(uow),
            orchestrator,
            tokenService,
            connectionRegistry ?? new RunnerConnectionRegistry(
                new NullHubContext(),
                NullLogger<RunnerConnectionRegistry>.Instance),
            Options.Create(new ProxyOptions { Host = "proxy.local", Port = 1080 }),
            new GitHubSandboxTokenProvider(
                Options.Create(gitHubOptions ?? new GitHubSandboxTokenOptions())),
            NullLogger<SandboxService>.Instance);

    private static (AgentTask Task, TaskRun Run) CreateTaskAndRun(
        string? existingPvcName,
        string repositoryUrl = "https://example.invalid/repo.git")
    {
        var taskId = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = taskId,
            Title = "Task",
            Prompt = "Prompt",
            Status = AgentTaskStatus.Running,
            RepositoryUrl = repositoryUrl,
            BranchName = "main",
            PvcName = existingPvcName,
            HarnessType = HarnessType.Mock
        };
        var run = new TaskRun
        {
            Id = Guid.NewGuid(),
            TaskId = taskId,
            HarnessType = HarnessType.Mock,
            Status = RunStatus.Starting
        };
        return (task, run);
    }

    private sealed class NullHubContext : IHubContext<RunnerHub, IRunnerClient>
    {
        public IHubClients<IRunnerClient> Clients => throw new NotImplementedException();
        public IGroupManager Groups => throw new NotImplementedException();
    }

    private sealed class FakeRunnerTokenService : IRunnerTokenService
    {
        public string IssueToken(Guid runId, Guid taskId, string podName) => $"tok:{runId}:{taskId}:{podName}";
        public TokenValidationParameters CreateValidationParameters() => new();
    }

    private sealed class RecordingOrchestrator(List<string> events) : ISandboxOrchestrator
    {
        public StartSandboxRequest? LastStartRequest { get; private set; }
        public StartedSandbox? OverrideStarted { get; set; }
        public List<(Guid RunId, string? SandboxId)> CleanupCalls { get; } = [];

        public Task<StartedSandbox> StartSandboxAsync(StartSandboxRequest request, CancellationToken cancellationToken = default)
        {
            events.Add("start-orchestrator");
            LastStartRequest = request;

            if (OverrideStarted is not null)
            {
                return Task.FromResult(OverrideStarted);
            }

            var volumeId = string.IsNullOrWhiteSpace(request.ExistingVolumeId)
                ? SandboxResourceNames.PvcName(request.TaskId)
                : request.ExistingVolumeId.Trim();
            var sandboxId = SandboxResourceNames.PodName(request.RunId);
            return Task.FromResult(new StartedSandbox(SandboxId: sandboxId, VolumeId: volumeId, SecretName: SandboxResourceNames.SecretName(request.RunId)));
        }

        public Task CleanupRunAsync(Guid runId, string? sandboxId = null, CancellationToken cancellationToken = default)
        {
            CleanupCalls.Add((runId, sandboxId));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SandboxObservedState>> ListManagedSandboxesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SandboxObservedState>>([]);
    }

    private sealed class FakeUnitOfWorkFactory(IControlPlaneUnitOfWork uow) : IUnitOfWorkFactory<IControlPlaneUnitOfWork>
    {
        public Task ExecuteAsync(Func<IControlPlaneUnitOfWork, Task> operation, CancellationToken ct = default) => operation(uow);
        public Task<T> ExecuteAsync<T>(Func<IControlPlaneUnitOfWork, Task<T>> operation, CancellationToken ct = default) => operation(uow);
        public Task<T> ExecuteReadOnlyAsync<T>(Func<IControlPlaneUnitOfWork, Task<T>> operation, CancellationToken ct = default) => operation(uow);
    }

    private sealed class RecordingUnitOfWork(List<string> events) : IControlPlaneUnitOfWork
    {
        public RecordingAgentTaskRepository AgentTaskRepo { get; } = new(events);
        public RecordingTaskRunRepository TaskRunRepo { get; } = new(events);

        public IAgentTaskRepository AgentTasks => AgentTaskRepo;
        public ITaskRunRepository TaskRuns => TaskRunRepo;
        public ITaskMessageRepository TaskMessages => throw new NotImplementedException();

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<T> ExecuteInTransactionAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();
        public Task<bool> TryAcquireAdvisoryTransactionLockAsync(string lockKey, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class RecordingAgentTaskRepository(List<string> events) : IAgentTaskRepository
    {
        public List<(Guid TaskId, string PvcName)> PvcUpdates { get; } = [];

        public Task<int> UpdatePvcNameAsync(Guid id, string pvcName, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
        {
            events.Add("persist-pvc");
            PvcUpdates.Add((id, pvcName));
            return Task.FromResult(1);
        }

        public Task<AgentTask?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentTask?> GetByIdReadOnlyAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentTask?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<AgentTask>> GetByStatusAsync(AgentTaskStatus status, int take = 50, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<AgentTaskSummary>> GetRecentSummariesAsync(int take = 50, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentTask?> TryLockNextClaimableAsync(IReadOnlyCollection<string> excludedPvcs, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<int> UpdateStatusIfInAsync(Guid id, IReadOnlyCollection<AgentTaskStatus> expectedStatuses, AgentTaskStatus newStatus, DateTimeOffset updatedAt, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Add(AgentTask task) => throw new NotImplementedException();
        public void Update(AgentTask task) => throw new NotImplementedException();
    }

    private sealed class RecordingTaskRunRepository(List<string> events) : ITaskRunRepository
    {
        public List<(Guid RunId, string PodName, string PvcName)> SandboxNameUpdates { get; } = [];

        public Task<int> UpdateSandboxNamesAsync(Guid id, string podName, string pvcName, CancellationToken cancellationToken = default)
        {
            events.Add("persist-run");
            SandboxNameUpdates.Add((id, podName, pvcName));
            return Task.FromResult(1);
        }

        public Task<TaskRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TaskRun?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TaskRun?> GetActiveByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TaskRun?> GetActiveByTaskIdForUpdateAsync(Guid taskId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TaskRun?> GetActiveByPvcNameAsync(string pvcName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> HasActiveByPvcNameAsync(string pvcName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Guid?> GetIdByTaskIdAndStatusAsync(Guid taskId, RunStatus status, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<TaskRun>> GetAllActiveAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<TaskRun>> GetByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<TaskRun>> GetRecentByTaskIdAsync(Guid taskId, int take = 50, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<int> MarkFailedAsync(Guid id, string errorCode, string errorMessage, DateTimeOffset completedAt, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<int> TryMarkTerminalIfActiveAsync(Guid id, RunStatus targetStatus, RunOutcome outcome, string errorCode, string errorMessage, DateTimeOffset completedAt, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Add(TaskRun run) => throw new NotImplementedException();
        public void Update(TaskRun run) => throw new NotImplementedException();
    }
}
