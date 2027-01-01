using ControlPlane.Data.Entities;
using ControlPlane.Data.Repositories;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using ControlPlane.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public class SandboxServiceTests
{
    [Fact]
    public async Task StartAsync_PersistsBindingBeforeStartingOrchestrator_AndIssuesToken()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events);
        var tokenService = new FakeRunnerTokenService();
        var service = CreateService(uow, orchestrator, tokenService);

        var request = CreateStartRequest(volumeId: null);
        var expectedVolumeId = SandboxResourceNames.PvcName(request.AgentTaskId);
        var expectedSandboxId = SandboxResourceNames.PodName(request.TaskRunId);

        var session = await service.StartAsync(request);

        Assert.Equal(["persist-volume", "persist-run", "start-orchestrator"], events);
        Assert.Equal(request.AgentTaskId, session.AgentTaskId);
        Assert.Equal(request.TaskRunId, session.TaskRunId);
        Assert.Equal(expectedSandboxId, session.SandboxId);
        Assert.Equal(expectedVolumeId, session.VolumeId);
        Assert.Equal($"tok:{request.TaskRunId}:{request.AgentTaskId}:{expectedSandboxId}", session.AuthToken);
        Assert.False(session.HasGitHubToken);

        Assert.NotNull(orchestrator.LastLaunchSpec);
        Assert.Equal(expectedVolumeId, orchestrator.LastLaunchSpec!.ExistingVolumeId);
        Assert.Equal("proxy.local", orchestrator.LastLaunchSpec.ProxyHost);
        Assert.Equal(1080, orchestrator.LastLaunchSpec.ProxyPort);
        Assert.Null(orchestrator.LastLaunchSpec.GitHubToken);
    }

    [Fact]
    public async Task StartAsync_ReusesProvidedVolumeId()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events);
        var service = CreateService(uow, orchestrator, new FakeRunnerTokenService());

        var request = CreateStartRequest(volumeId: "  agent-pvc-existing  ");

        await service.StartAsync(request);

        Assert.Equal("agent-pvc-existing", orchestrator.LastLaunchSpec!.ExistingVolumeId);
        Assert.Equal("agent-pvc-existing", Assert.Single(uow.AgentTaskRepo.VolumeUpdates).VolumeId);
    }

    [Fact]
    public async Task StartAsync_WhenOrchestratorReturnsDifferentIds_UpdatesPersistedBinding()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events)
        {
            OverrideStarted = new StartedSandbox(SandboxId: "custom-sandbox", VolumeId: "custom-volume", SecretName: "custom-secret")
        };
        var service = CreateService(uow, orchestrator, new FakeRunnerTokenService());

        var request = CreateStartRequest(volumeId: null);

        var session = await service.StartAsync(request);

        Assert.Equal("custom-sandbox", session.SandboxId);
        Assert.Equal("custom-volume", session.VolumeId);
        Assert.Equal(2, uow.AgentTaskRepo.VolumeUpdates.Count);
        Assert.Equal("custom-volume", uow.AgentTaskRepo.VolumeUpdates[^1].VolumeId);
        Assert.Equal(2, uow.TaskRunRepo.SandboxBindingUpdates.Count);
        Assert.Equal(
            ("custom-sandbox", "custom-volume"),
            (uow.TaskRunRepo.SandboxBindingUpdates[^1].SandboxId, uow.TaskRunRepo.SandboxBindingUpdates[^1].VolumeId));
    }

    [Fact]
    public async Task StartAsync_ForwardsConfiguredGitHubToken_AndRedactsSecretsInSessionToString()
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events);
        var service = CreateService(uow, orchestrator, new FakeRunnerTokenService(), gitHubToken: "  ghp_super_secret_token  ");

        var request = CreateStartRequest(volumeId: null);

        var session = await service.StartAsync(request);

        Assert.True(session.HasGitHubToken);
        Assert.Equal("ghp_super_secret_token", orchestrator.LastLaunchSpec!.GitHubToken);

        var rendered = session.ToString();
        Assert.Contains("AuthToken = [REDACTED]", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(session.AuthToken, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_super_secret_token", rendered, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task StartAsync_WhenGitHubTokenIsEmptyOrWhitespace_OmitsToken(string gitHubToken)
    {
        var events = new List<string>();
        var uow = new RecordingUnitOfWork(events);
        var orchestrator = new RecordingOrchestrator(events);
        var service = CreateService(uow, orchestrator, new FakeRunnerTokenService(), gitHubToken: gitHubToken);

        var session = await service.StartAsync(CreateStartRequest(volumeId: null));

        Assert.False(session.HasGitHubToken);
        Assert.Null(orchestrator.LastLaunchSpec!.GitHubToken);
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
        IRunnerCommandDispatcher? connectionRegistry = null,
        string? gitHubToken = null)
    {
        var configValues = new Dictionary<string, string?>();
        if (gitHubToken is not null)
        {
            configValues["GITHUB_SANDBOX_TOKEN"] = gitHubToken;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        return new SandboxService(
            new FakeUnitOfWorkFactory(uow),
            orchestrator,
            tokenService,
            connectionRegistry ?? new RunnerConnectionRegistry(
                new NullHubContext(),
                NullLogger<RunnerConnectionRegistry>.Instance),
            Options.Create(new ProxyOptions { Host = "proxy.local", Port = 1080 }),
            configuration,
            NullLogger<SandboxService>.Instance);
    }

    private static SandboxStartRequest CreateStartRequest(string? volumeId) =>
        new(
            AgentTaskId: Guid.NewGuid(),
            TaskRunId: Guid.NewGuid(),
            VolumeId: volumeId,
            HarnessType: HarnessType.Mock);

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
        public SandboxLaunchSpec? LastLaunchSpec { get; private set; }
        public StartedSandbox? OverrideStarted { get; set; }
        public List<(Guid RunId, string? SandboxId)> CleanupCalls { get; } = [];

        public Task<StartedSandbox> StartSandboxAsync(SandboxLaunchSpec spec, CancellationToken cancellationToken = default)
        {
            events.Add("start-orchestrator");
            LastLaunchSpec = spec;

            if (OverrideStarted is not null)
            {
                return Task.FromResult(OverrideStarted);
            }

            var volumeId = string.IsNullOrWhiteSpace(spec.ExistingVolumeId)
                ? SandboxResourceNames.PvcName(spec.TaskId)
                : spec.ExistingVolumeId.Trim();
            var sandboxId = SandboxResourceNames.PodName(spec.RunId);
            return Task.FromResult(new StartedSandbox(SandboxId: sandboxId, VolumeId: volumeId, SecretName: SandboxResourceNames.SecretName(spec.RunId)));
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
        public List<(Guid TaskId, string VolumeId)> VolumeUpdates { get; } = [];

        public Task<int> UpdateVolumeIdAsync(Guid id, string volumeId, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
        {
            events.Add("persist-volume");
            VolumeUpdates.Add((id, volumeId));
            return Task.FromResult(1);
        }

        public Task<AgentTask?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentTask?> GetByIdReadOnlyAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentTask?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<AgentTask>> GetByStatusAsync(AgentTaskStatus status, int take = 50, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<AgentTaskSummary>> GetRecentSummariesAsync(int take = 50, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentTask?> TryLockNextClaimableAsync(IReadOnlyCollection<string> excludedVolumes, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<int> UpdateStatusIfInAsync(Guid id, IReadOnlyCollection<AgentTaskStatus> expectedStatuses, AgentTaskStatus newStatus, DateTimeOffset updatedAt, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Add(AgentTask task) => throw new NotImplementedException();
        public void Update(AgentTask task) => throw new NotImplementedException();
    }

    private sealed class RecordingTaskRunRepository(List<string> events) : ITaskRunRepository
    {
        public List<(Guid RunId, string SandboxId, string VolumeId)> SandboxBindingUpdates { get; } = [];

        public Task<int> UpdateSandboxBindingAsync(Guid id, string sandboxId, string volumeId, CancellationToken cancellationToken = default)
        {
            events.Add("persist-run");
            SandboxBindingUpdates.Add((id, sandboxId, volumeId));
            return Task.FromResult(1);
        }

        public Task<TaskRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TaskRun?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TaskRun?> GetActiveByTaskIdAsync(Guid taskId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TaskRun?> GetActiveByTaskIdForUpdateAsync(Guid taskId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TaskRun?> GetActiveByVolumeIdAsync(string volumeId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> HasActiveByVolumeIdAsync(string volumeId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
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
