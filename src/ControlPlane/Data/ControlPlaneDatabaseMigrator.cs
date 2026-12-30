using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Data;

/// <summary>
/// Applies EF Core migrations safely across concurrent replicas/initContainers using
/// a PostgreSQL session advisory lock.
/// </summary>
public sealed class ControlPlaneDatabaseMigrator(
    IDbContextFactory<ControlPlaneDbContext> dbContextFactory,
    ILogger<ControlPlaneDatabaseMigrator> logger)
{
    // Stable arbitrary 64-bit key for PostgreSQL advisory lock during schema migrations.
    private const long MigrationLockKey = 728391045123456789L;

    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await using var strategyProbeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = strategyProbeDb.Database.CreateExecutionStrategy();

        // Execute the entire Open -> Lock -> Migrate -> Unlock unit inside the execution strategy
        // with a fresh DbContext per attempt so a transient disconnect never silently loses the advisory lock.
        await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);

                var lockAcquired = false;
                try
                {
                    logger.LogInformation("Acquiring PostgreSQL migration advisory lock ({LockKey})...", MigrationLockKey);
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT pg_advisory_lock({MigrationLockKey})",
                        ct).ConfigureAwait(false);
                    lockAcquired = true;

                    logger.LogInformation("Applying EF Core migrations for ControlPlaneDbContext...");
                    await db.Database.MigrateAsync(ct).ConfigureAwait(false);

                    logger.LogInformation("Database migrations completed.");
                }
                finally
                {
                    if (lockAcquired)
                    {
                        try
                        {
                            await db.Database.ExecuteSqlInterpolatedAsync(
                                $"SELECT pg_advisory_unlock({MigrationLockKey})",
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Failed to release PostgreSQL migration advisory lock.");
                        }
                    }

                    await db.Database.CloseConnectionAsync().ConfigureAwait(false);
                }
            },
            cancellationToken).ConfigureAwait(false);
    }
}
