using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Data;

/// <summary>
/// Applies EF Core migrations safely across concurrent replicas/initContainers using
/// a PostgreSQL session advisory lock, and seeds the default sing-box proxy profile.
/// </summary>
public sealed class ControlPlaneDatabaseMigrator(
    IDbContextFactory<ControlPlaneDbContext> dbContextFactory,
    ILogger<ControlPlaneDatabaseMigrator> logger)
{
    // Stable arbitrary 64-bit key for PostgreSQL advisory lock during schema migrations.
    private const long MigrationLockKey = 728391045123456789L;
    public const string DefaultProxyProfileName = "default";
    public const int DefaultSingBoxProxyPort = 10801;

    public async Task MigrateAndSeedAsync(CancellationToken cancellationToken = default)
    {
        await using var strategyProbeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = strategyProbeDb.Database.CreateExecutionStrategy();

        // Execute the entire Open -> Lock -> Migrate -> Seed -> Unlock unit inside the execution strategy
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

                    await SeedDefaultProxyProfileAsync(db, ct).ConfigureAwait(false);
                    logger.LogInformation("Database migrations and seed completed.");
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

    private static async Task SeedDefaultProxyProfileAsync(
        ControlPlaneDbContext db,
        CancellationToken cancellationToken)
    {
        var hasAnyProfile = await db.ProxyProfiles.AnyAsync(cancellationToken).ConfigureAwait(false);
        if (hasAnyProfile)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        db.ProxyProfiles.Add(new ProxyProfileEntity
        {
            Name = DefaultProxyProfileName,
            ProxyPort = DefaultSingBoxProxyPort,
            IsEnabled = true,
            Description = "Default sing-box proxy profile (port 10801).",
            CreatedAt = now,
            UpdatedAt = now
        });

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
