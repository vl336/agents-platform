using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Data.Configurations;

public class TaskRunConfiguration : IEntityTypeConfiguration<TaskRun>
{
    public const string ActiveRunSqlFilter =
        "\"Status\" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')";

    public const string ActivePvcSqlFilter =
        "\"PvcName\" IS NOT NULL AND \"Status\" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')";

    public void Configure(EntityTypeBuilder<TaskRun> builder)
    {
        builder.HasKey(r => r.Id);

        builder.Property(r => r.PodName)
            .HasMaxLength(253);

        builder.Property(r => r.PvcName)
            .HasMaxLength(253);

        builder.Property(r => r.ProxyProfile)
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(r => r.HarnessType)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(r => r.Status)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(r => r.Outcome)
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Property(r => r.ErrorCode)
            .HasMaxLength(100);

        builder.Property(r => r.ClaimedBy)
            .HasMaxLength(128);

        builder.Property(r => r.StartedAt)
            .HasDefaultValueSql("now()");

        builder.HasOne(r => r.Task)
            .WithMany(t => t.Runs)
            .HasForeignKey(r => r.TaskId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(r => r.HarnessProfile)
            .WithMany()
            .HasForeignKey(r => r.HarnessProfileId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(r => r.TaskId);
        builder.HasIndex(r => r.Status);
        builder.HasIndex(r => r.PodName);

        // Enforce at the database level: at most one active run per Task and per PVC.
        builder.HasIndex(r => r.TaskId)
            .HasDatabaseName("IX_TaskRuns_ActiveTaskId")
            .IsUnique()
            .HasFilter(ActiveRunSqlFilter);

        builder.HasIndex(r => r.PvcName)
            .HasDatabaseName("IX_TaskRuns_ActivePvcName")
            .IsUnique()
            .HasFilter(ActivePvcSqlFilter);
    }
}
