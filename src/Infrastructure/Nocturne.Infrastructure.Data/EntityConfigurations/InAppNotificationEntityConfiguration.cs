using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class InAppNotificationEntityConfiguration : IEntityTypeConfiguration<InAppNotificationEntity>
{
    public void Configure(EntityTypeBuilder<InAppNotificationEntity> entity)
    {
        // The bell, and the reads of everyone's active notifications and of the archived ones that age out.
        entity
            .HasIndex(n => new { n.TenantId, n.IsArchived, n.UserId })
            .HasDatabaseName("ix_in_app_notifications_tenant_archived_user");

        entity
            .HasIndex(n => new { n.TenantId, n.UserId, n.Type, n.SourceId })
            .HasDatabaseName("ix_in_app_notifications_tenant_user_type_source");

        entity.Property(e => e.IsArchived).HasDefaultValue(false);

        entity.Property(e => e.Category).HasConversion<string>();
        entity.Property(e => e.Urgency).HasConversion<string>();
        entity.Property(e => e.ArchiveReason).HasConversion<string>();
    }
}
