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
        await using var strategyContext = await dbContextFactory.CreateDbContextAsync(ct);
        var strategy = strategyContext.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(
            async token =>
            {
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(token);
                await using var transaction = await dbContext.Database.BeginTransactionAsync(token);

                try
                {
                    await operation(CreateUnitOfWork(dbContext));

                    await dbContext.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);
                }
                catch
                {
                    try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
                    throw;
                }
            },
            ct);
    }

    public async Task<T> ExecuteAsync<T>(Func<TUnitOfWork, Task<T>> operation, CancellationToken ct = default)
    {
        await using var strategyContext = await dbContextFactory.CreateDbContextAsync(ct);
        var strategy = strategyContext.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async token =>
            {
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(token);
                await using var transaction = await dbContext.Database.BeginTransactionAsync(token);

                try
                {
                    var result = await operation(CreateUnitOfWork(dbContext));

                    await dbContext.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);

                    return result;
                }
                catch
                {
                    try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
                    throw;
                }
            },
            ct);
    }
}
