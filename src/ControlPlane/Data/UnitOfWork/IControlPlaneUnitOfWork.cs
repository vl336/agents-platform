using ControlPlane.Data.Repositories;

namespace ControlPlane.Data.UnitOfWork;

public interface IControlPlaneUnitOfWork
{
    IAgentTaskRepository AgentTasks { get; }
    ITaskRunRepository TaskRuns { get; }
    ITaskMessageRepository TaskMessages { get; }
    IProxyProfileRepository ProxyProfiles { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    Task<T> ExecuteInTransactionAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken = default);

    Task<bool> TryAcquireAdvisoryTransactionLockAsync(
        string lockKey,
        CancellationToken cancellationToken = default);
}
