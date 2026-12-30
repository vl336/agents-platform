using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Data.UnitOfWork;

public abstract class UnitOfWorkFactory<TContext, TUnitOfWork>(
    IDbContextFactory<TContext> dbContextFactory)
    : IUnitOfWorkFactory<TUnitOfWork>
    where TContext : DbContext
{
    protected abstract TUnitOfWork CreateUnitOfWork(TContext context);

    public async Task ExecuteAsync(Func<TUnitOfWork, Task> operation, CancellationToken ct = default)
    {
        await using var strategyContext = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var strategy = strategyContext.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(
            async token =>
            {
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(token).ConfigureAwait(false);
                await using var transaction = await dbContext.Database.BeginTransactionAsync(token).ConfigureAwait(false);

                try
                {
                    await operation(CreateUnitOfWork(dbContext)).ConfigureAwait(false);

                    await dbContext.SaveChangesAsync(token).ConfigureAwait(false);
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                }
                catch
                {
                    try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    throw;
                }
            },
            ct).ConfigureAwait(false);
    }

    public async Task<T> ExecuteAsync<T>(Func<TUnitOfWork, Task<T>> operation, CancellationToken ct = default)
    {
        await using var strategyContext = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var strategy = strategyContext.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async token =>
            {
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(token).ConfigureAwait(false);
                await using var transaction = await dbContext.Database.BeginTransactionAsync(token).ConfigureAwait(false);

                try
                {
                    var result = await operation(CreateUnitOfWork(dbContext)).ConfigureAwait(false);

                    await dbContext.SaveChangesAsync(token).ConfigureAwait(false);
                    await transaction.CommitAsync(token).ConfigureAwait(false);

                    return result;
                }
                catch
                {
                    try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    throw;
                }
            },
            ct).ConfigureAwait(false);
    }

    public async Task<T> ExecuteReadOnlyAsync<T>(Func<TUnitOfWork, Task<T>> operation, CancellationToken ct = default)
    {
        await using var strategyContext = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var strategy = strategyContext.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async token =>
            {
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(token).ConfigureAwait(false);
                return await operation(CreateUnitOfWork(dbContext)).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }
}
