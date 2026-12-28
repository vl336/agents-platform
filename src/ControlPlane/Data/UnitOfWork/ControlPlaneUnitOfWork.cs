using ControlPlane.Data.Repositories;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Data.UnitOfWork;

internal sealed class ControlPlaneUnitOfWork(ControlPlaneDbContext dbContext)
    : IControlPlaneUnitOfWork
{
    public IAgentTaskRepository AgentTasks { get; } = new AgentTaskRepository(dbContext);
    public ITaskRunRepository TaskRuns { get; } = new TaskRunRepository(dbContext);
    public ITaskMessageRepository TaskMessages { get; } = new TaskMessageRepository(dbContext);
    public IProxyProfileRepository ProxyProfiles { get; } = new ProxyProfileRepository(dbContext);
    public IHarnessAccountProfileRepository HarnessAccountProfiles { get; } = new HarnessAccountProfileRepository(dbContext);

    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
            async ct =>
            {
                dbContext.ChangeTracker.Clear();
                await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
                try
                {
                    var result = await operation();
                    await dbContext.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return result;
                }
                catch
                {
                    try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
                    throw;
                }
            },
            cancellationToken);
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        dbContext.SaveChangesAsync(cancellationToken);
}
