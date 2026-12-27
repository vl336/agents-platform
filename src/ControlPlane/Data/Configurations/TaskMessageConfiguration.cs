using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Data.Configurations;

public class TaskMessageConfiguration : IEntityTypeConfiguration<TaskMessage>
{
    public void Configure(EntityTypeBuilder<TaskMessage> builder)
    {
        builder.HasKey(m => m.Id);

        builder.Property(m => m.Kind)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(m => m.Content)
            .IsRequired();

        builder.Property(m => m.MetadataJson)
            .HasColumnType("jsonb");

        builder.Property(m => m.CreatedAt)
            .HasDefaultValueSql("now()");

        builder.HasOne(m => m.Task)
            .WithMany(t => t.Messages)
            .HasForeignKey(m => m.TaskId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(m => m.Run)
            .WithMany(r => r.Messages)
            .HasForeignKey(m => m.RunId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(m => new { m.TaskId, m.CreatedAt });
        builder.HasIndex(m => new { m.RunId, m.Sequence }, "IX_TaskMessages_RunId_Sequence")
            .IsUnique()
            .HasFilter("\"RunId\" IS NOT NULL AND \"Sequence\" IS NOT NULL");
        builder.HasIndex(m => m.EventId)
            .IsUnique()
            .HasFilter("\"EventId\" IS NOT NULL");
    }
}
