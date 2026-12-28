using ControlPlane.Data.Configurations;
using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace ControlPlane.Data;

public class ControlPlaneDbContext(DbContextOptions<ControlPlaneDbContext> options)
    : DbContext(options)
{
    public DbSet<AgentTask> AgentTasks => Set<AgentTask>();
    public DbSet<TaskRun> TaskRuns => Set<TaskRun>();
    public DbSet<TaskMessage> TaskMessages => Set<TaskMessage>();
    public DbSet<ProxyProfileEntity> ProxyProfiles => Set<ProxyProfileEntity>();
    public DbSet<HarnessAccountProfile> HarnessAccountProfiles => Set<HarnessAccountProfile>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new AgentTaskConfiguration());
        modelBuilder.ApplyConfiguration(new TaskRunConfiguration());
        modelBuilder.ApplyConfiguration(new TaskMessageConfiguration());
        modelBuilder.ApplyConfiguration(new ProxyProfileConfiguration());
        modelBuilder.ApplyConfiguration(new HarnessAccountProfileConfiguration());
        modelBuilder.ApplyConfiguration(new WebhookDeliveryConfiguration());

        base.OnModelCreating(modelBuilder);
    }
}

/// <summary>
/// Design-time factory for `dotnet ef migrations` commands without requiring Aspire or a live database.
/// </summary>
public sealed class ControlPlaneDbContextFactory : IDesignTimeDbContextFactory<ControlPlaneDbContext>
{
    public ControlPlaneDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__agents-platform")
            ?? "Host=localhost;Port=5432;Database=agents_platform;Username=postgres;Password=postgres";

        var optionsBuilder = new DbContextOptionsBuilder<ControlPlaneDbContext>();
        optionsBuilder.UseNpgsql(connectionString);
        return new ControlPlaneDbContext(optionsBuilder.Options);
    }
}
