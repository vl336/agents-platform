using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Data.Configurations;

public class WebhookDeliveryConfiguration : IEntityTypeConfiguration<WebhookDelivery>
{
    public void Configure(EntityTypeBuilder<WebhookDelivery> builder)
    {
        builder.HasKey(w => w.DeliveryId);

        builder.Property(w => w.DeliveryId)
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(w => w.Provider)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(w => w.EventType)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(w => w.Repository)
            .HasMaxLength(200);

        builder.Property(w => w.ReceivedAt)
            .HasDefaultValueSql("now()");

        builder.HasIndex(w => w.ReceivedAt);
    }
}
