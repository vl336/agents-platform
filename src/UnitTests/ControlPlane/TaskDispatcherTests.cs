using ControlPlane.Data;
using ControlPlane.Data.Entities;
using ControlPlane.Data.Repositories;
using ControlPlane.Data.UnitOfWork;
using ControlPlane.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public class TaskDispatcherTests
{
    [Fact]
    public async Task DispatchOnceAsync_WhenQueueEmpty_ReturnsNullWithoutStartingSandbox()
    {
        var queue = new FakeTaskQueueService(nextClaim: null);
        var uow = new RecordingUnitOfWork();
        var sandbox = new FakeSandboxService();
        var dispatcher = CreateDispatcher(queue, uow, sandbox);

        var result = await dispatcher.DispatchOnceAsync();

        Assert.Null(result);
        Assert.Equal(0, sandbox.StartCalls);
        Assert.Equal(0, sandbox.StopCalls);
        Assert.Empty(uow.TaskRunRepo.MarkedFailed);
    }

    [Fact]
    public async Task DispatchOnceAsync_WhenTaskClaimed_StartsSandboxAndReturnsSession()
    {
        var (task, run) = CreateClaimedPair();
        var expectedSession = new SandboxSession(task.Id, run.Id, "sandbox-1", "volume-1", "jwt-token", HasGitHubToken: true);
        var queue = new FakeTaskQueueService(new ClaimedTaskRun(task, run));
        var uow = new RecordingUnitOfWork();
        var sandbox = new FakeSandboxService { SessionToReturn = expectedSession };
        var dispatcher = CreateDispatcher(queue, uow, sandbox);

        var result = await dispatcher.DispatchOnceAsync();

        Assert.Equal(expectedSession, result);
        Assert.Equal(1, sandbox.StartCalls);
        Assert.NotNull(sandbox.LastStartRequest);
        Assert.Equal(task.Id, sandbox.LastStartRequest!.AgentTaskId);
        Assert.Equal(run.Id, sandbox.LastStartRequest.TaskRunId);
        Assert.Equal(task.VolumeId, sandbox.LastStartRequest.VolumeId);
        Assert.Equal(task.RepositoryUrl, sandbox.LastStartRequest.RepositoryUrl);
        Assert.Equal(run.HarnessType, sandbox.LastStartRequest.HarnessType);
        Assert.Equal(0, sandbox.StopCalls);
        Assert.Empty(uow.TaskRunRepo.MarkedFailed);
    }

    [Fact]
    public async Task DispatchOnceAsync_WhenSandboxStartFails_MarksRunFailedAndStopsSandbox()
    {
        var (task, run) = CreateClaimedPair();
        var queue = new FakeTaskQueueService(new ClaimedTaskRun(task, run));
        var uow = new RecordingUnitOfWork();
        var sandbox = new FakeSandboxService { StartException = new InvalidOperationException("boom") };
        var dispatcher = CreateDispatcher(queue, uow, sandbox);

        var result = await dispatcher.DispatchOnceAsync();

        Assert.Null(result);
        Assert.Equal(1, sandbox.StopCalls);
        Assert.Equal(run.Id, sandbox.LastStoppedRunId);

        var failedRun = Assert.Single(uow.TaskRunRepo.MarkedFailed);
        Assert.Equal(run.Id, failedRun.RunId);
        Assert.Equal("SANDBOX_START_FAILED", failedRun.ErrorCode);
        Assert.Equal("boom", failedRun.ErrorMessage);

        var taskStatusUpdate = Assert.Single(uow.AgentTaskRepo.StatusUpdates);
        Assert.Equal(task.Id, taskStatusUpdate.TaskId);
        Assert.Equal(AgentTaskStatus.Failed, taskStatusUpdate.NewStatus);
    }

    [Fact]
    public async Task DispatchOnceAsync_WhenCancelledDuringStart_MarksRunFailedStopsSandboxAndRethrows()
    {
        var (task, run) = CreateClaimedPair();
        var queue = new FakeTaskQueueService(new ClaimedTaskRun(task, run));
        var uow = new RecordingUnitOfWork();
        var sandbox = new FakeSandboxService { StartException = new OperationCanceledException("cancelled") };
        var dispatcher = CreateDispatcher(queue, uow, sandbox);

        await Assert.ThrowsAsync<OperationCanceledException>(() => dispatcher.DispatchOnceAsync());

        Assert.Equal(1, sandbox.StopCalls);
        Assert.Equal(run.Id, sandbox.LastStoppedRunId);
        Assert.Single(uow.TaskRunRepo.MarkedFailed);
        Assert.Single(uow.AgentTaskRepo.StatusUpdates);
    }

    [Fact]
    public async Task DispatchOnceAsync_WhenStopThrowsAfterStartFailure_SwallowsCleanupErrorAndReturnsNull()
    {
        var (task, run) = CreateClaimedPair();
        var queue = new FakeTaskQueueService(new ClaimedTaskRun(task, run));
        var uow = new RecordingUnitOfWork();
        var sandbox = new FakeSandboxService
        {
            StartException = new InvalidOperationException("start failed"),
            StopException = new InvalidOperationException("cleanup failed")
        };
        var dispatcher = CreateDispatcher(queue, uow, sandbox);

        var result = await dispatcher.DispatchOnceAsync();

        Assert.Null(result);
        Assert.Equal(1, sandbox.StopCalls);
        Assert.Single(uow.TaskRunRepo.MarkedFailed);
    }

    [Fact]
    public async Task DispatchOnceAsync_WhenStopThrowsAfterCancellation_RethrowsOriginalOperationCanceledException()
    {
        var (task, run) = CreateClaimedPair();
        var queue = new FakeTaskQueueService(new ClaimedTaskRun(task, run));
        var uow = new RecordingUnitOfWork();
        var sandbox = new FakeSandboxService
        {
            StartException = new OperationCanceledException("cancelled"),
            StopException = new InvalidOperationException("cleanup failed")
        };
        var dispatcher = CreateDispatcher(queue, uow, sandbox);

        await Assert.ThrowsAsync<OperationCanceledException>(() => dispatcher.DispatchOnceAsync());
        Assert.Equal(1, sandbox.StopCalls);
    }

    [Fact]
    public async Task DispatchOnceAsync_WhenMarkStartFailedThrows_StillStopsSandbox()
    {
        var (task, run) = CreateClaimedPair();
        var queue = new FakeTaskQueueService(new ClaimedTaskRun(task, run));
        var uow = new RecordingUnitOfWork { ThrowOnMarkFailed = true };
        var sandbox = new FakeSandboxService { StartException = new InvalidOperationException("start failed") };
        var dispatcher = CreateDispatcher(queue, uow, sandbox);

        var result = await dispatcher.DispatchOnceAsync();

        Assert.Null(result);
        Assert.Equal(1, sandbox.StopCalls);
        Assert.Equal(run.Id, sandbox.LastStoppedRunId);
    }

    private static TaskDispatcher CreateDispatcher(
        ITaskQueueService queue,
        RecordingUnitOfWork uow,
        ISandboxService sandbox) =>
        new(
            queue,
            new FakeUnitOfWorkFactory(uow),
            sandbox,
            Options.Create(new TaskDispatcherOptions { WorkerId = "test-worker" }),
            NullLogger<TaskDispatcher>.Instance);

    private static (AgentTask Task, TaskRun Run) CreateClaimedPair()
    {
        var taskId = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = taskId,
            Title = "Test Task",
            Prompt = "Do work",
            Status = AgentTaskStatus.Running,
            RepositoryUrl = "https://github.com/org/repo.git",
            BranchName = "main",
            VolumeId = "vol-existing",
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

    private sealed class FakeTaskQueueService(ClaimedTaskRun? nextClaim) : ITaskQueueService
    {
        public Task<ClaimedTaskRun?> TryClaimNextTaskAsync(string workerId, CancellationToken cancellationToken = default) =>
            Task.FromResult(nextClaim);
    }

    private sealed class FakeSandboxService : ISandboxService
    {
        public SandboxSession? SessionToReturn { get; set; }
        public Exception? StartException { get; set; }
        public Exception? StopException { get; set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public SandboxStartRequest? LastStartRequest { get; private set; }
        public Guid? LastStoppedRunId { get; private set; }

        public Task<SandboxSession> StartAsync(SandboxStartRequest request, CancellationToken cancellationToken = default)
        {
            StartCalls++;
            LastStartRequest = request;

            if (StartException is not null)
            {
                return Task.FromException<SandboxSession>(StartException);
            }

            return Task.FromResult(SessionToReturn ?? new SandboxSession(request.AgentTaskId, request.TaskRunId, $"sbx-{request.TaskRunId:N}", request.VolumeId ?? $"vol-{request.AgentTaskId:N}", "tok"));
        }

        public Task StopAsync(Guid taskRunId, CancellationToken cancellationToken = default)
        {
            StopCalls++;
            LastStoppedRunId = taskRunId;

            if (StopException is not null)
            {
                return Task.FromException(StopException);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeUnitOfWorkFactory(IControlPlaneUnitOfWork uow) : IUnitOfWorkFactory<IControlPlaneUnitOfWork>
    {
        public Task ExecuteAsync(Func<IControlPlaneUnitOfWork, Task> operation, CancellationToken ct = default) =>
            operation(uow);

        public Task<T> ExecuteAsync<T>(Func<IControlPlaneUnitOfWork, Task<T>> operation, CancellationToken ct = default) =>
            operation(uow);

        public Task<T> ExecuteReadOnlyAsync<T>(Func<IControlPlaneUnitOfWork, Task<T>> operation, CancellationToken ct = default) =>
            operation(uow);
    }

    private sealed class RecordingUnitOfWork : IControlPlaneUnitOfWork
    {
        public bool ThrowOnMarkFailed
        {
            get => TaskRunRepo.ThrowOnMarkFailed;
            set => TaskRunRepo.ThrowOnMarkFailed = value;
        }

        public RecordingAgentTaskRepository AgentTaskRepo { get; } = new();
        public RecordingTaskRunRepository TaskRunRepo { get; } = new();

        public IAgentTaskRepository AgentTasks => AgentTaskRepo;
        public ITaskRunRepository TaskRuns => TaskRunRepo;
        public ITaskMessageRepository TaskMessages => throw new NotImplementedException();

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<T> ExecuteInTransactionAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();
        public Task<bool> TryAcquireAdvisoryTransactionLockAsync(string lockKey, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class RecordingAgentTaskRepository : IAgentTaskRepository
    {
        public List<(Guid TaskId, AgentTaskStatus NewStatus)> StatusUpdates { get; } = [];

        public Task<int> UpdateStatusIfInAsync(
            Guid id,
            IReadOnlyCollection<AgentTaskStatus> expectedStatuses,
            AgentTaskStatus newStatus,
            DateTimeOffset updatedAt,
            CancellationToken cancellationToken = default)
        {
            StatusUpdates.Add((id, newStatus));
            return Task.FromResult(1);
        }

        public Task<AgentTask?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentTask?> GetByIdReadOnlyAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentTask?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<AgentTask>> GetByStatusAsync(AgentTaskStatus status, int take = 50, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<AgentTaskSummary>> GetRecentSummariesAsync(int take = 50, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentTask?> TryLockNextClaimableAsync(IReadOnlyCollection<string> excludedVolumes, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<int> UpdateVolumeIdAsync(Guid id, string volumeId, DateTimeOffset updatedAt, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Add(AgentTask task) => throw new NotImplementedException();
        public void Update(AgentTask task) => throw new NotImplementedException();
    }

    private sealed class RecordingTaskRunRepository : ITaskRunRepository
    {
        public bool ThrowOnMarkFailed { get; set; }
        public List<(Guid RunId, string ErrorCode, string ErrorMessage)> MarkedFailed { get; } = [];

        public Task<int> MarkFailedAsync(
            Guid id,
            string errorCode,
            string errorMessage,
            DateTimeOffset completedAt,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnMarkFailed)
            {
                throw new InvalidOperationException("DB unavailable");
            }

            MarkedFailed.Add((id, errorCode, errorMessage));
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
        public Task<int> UpdateSandboxBindingAsync(Guid id, string sandboxId, string volumeId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<int> TryMarkTerminalIfActiveAsync(Guid id, RunStatus targetStatus, RunOutcome outcome, string errorCode, string errorMessage, DateTimeOffset completedAt, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Add(TaskRun run) => throw new NotImplementedException();
        public void Update(TaskRun run) => throw new NotImplementedException();
    }
}
