using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Data.Configurations;

public class HarnessAccountProfileConfiguration : IEntityTypeConfiguration<HarnessAccountProfile>
{
    public void Configure(EntityTypeBuilder<HarnessAccountProfile> builder)
    {
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Name)
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(p => p.HarnessType)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(p => p.Status)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(p => p.StatusReason)
            .HasMaxLength(500);

        builder.Property(p => p.CreatedAt)
            .HasDefaultValueSql("now()");

        builder.Property(p => p.UpdatedAt)
            .HasDefaultValueSql("now()");

        builder.HasIndex(p => p.Name)
            .IsUnique();
        builder.HasIndex(p => new { p.HarnessType, p.Status });
    }
}
