using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Data.Configurations;

public class ProxyProfileConfiguration : IEntityTypeConfiguration<ProxyProfileEntity>
{
    public void Configure(EntityTypeBuilder<ProxyProfileEntity> builder)
    {
        builder.HasKey(p => p.Name);

        builder.Property(p => p.Name)
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(p => p.ProxyPort)
            .IsRequired();

        builder.Property(p => p.ExpectedExitIp)
            .HasMaxLength(64);

        builder.Property(p => p.ExpectedExitCidr)
            .HasMaxLength(64);

        builder.Property(p => p.Description)
            .HasMaxLength(500);

        builder.Property(p => p.IsEnabled)
            .HasDefaultValue(true);

        builder.Property(p => p.CreatedAt)
            .HasDefaultValueSql("now()");

        builder.Property(p => p.UpdatedAt)
            .HasDefaultValueSql("now()");

        builder.HasIndex(p => p.ProxyPort)
            .IsUnique();
    }
}
