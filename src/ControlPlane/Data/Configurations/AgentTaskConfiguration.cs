using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Data.Configurations;

public class AgentTaskConfiguration : IEntityTypeConfiguration<AgentTask>
{
    public void Configure(EntityTypeBuilder<AgentTask> builder)
    {
        builder.ToTable(t => t.HasCheckConstraint(
            "CK_AgentTasks_PvcName_NotBlank",
            "\"PvcName\" IS NULL OR btrim(\"PvcName\") <> ''"));

        builder.HasKey(t => t.Id);

        builder.Property(t => t.Title)
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(t => t.Prompt)
            .IsRequired();

        builder.Property(t => t.Status)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(t => t.RepositoryUrl)
            .HasMaxLength(500)
            .IsRequired();

        builder.Property(t => t.BranchName)
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(t => t.PvcName)
            .HasMaxLength(253);

        builder.Property(t => t.ProxyProfile)
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(t => t.HarnessType)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(t => t.OptionsJson)
            .HasColumnType("jsonb");

        builder.Property(t => t.ExternalProvider)
            .HasMaxLength(32);

        builder.Property(t => t.ExternalKey)
            .HasMaxLength(256);

        builder.Property(t => t.ExternalMetadataJson)
            .HasColumnType("jsonb");

        builder.Property(t => t.CreatedAt)
            .HasDefaultValueSql("now()");

        builder.Property(t => t.UpdatedAt)
            .HasDefaultValueSql("now()");

        builder.HasOne<ProxyProfileEntity>()
            .WithMany()
            .HasForeignKey(t => t.ProxyProfile)
            .HasPrincipalKey(p => p.Name)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(t => t.HarnessProfile)
            .WithMany()
            .HasForeignKey(t => t.HarnessProfileId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(t => t.Status);
        builder.HasIndex(t => t.CreatedAt);
        builder.HasIndex(t => t.PvcName);
        builder.HasIndex(t => new { t.CreatedAt, t.Id }, "IX_AgentTasks_PendingQueue")
            .HasFilter("\"Status\" = 'Pending'");
        builder.HasIndex(t => new { t.ExternalProvider, t.ExternalKey }, "IX_AgentTasks_ExternalSource")
            .IsUnique()
            .HasFilter("\"ExternalProvider\" IS NOT NULL AND \"ExternalKey\" IS NOT NULL");
    }
}
