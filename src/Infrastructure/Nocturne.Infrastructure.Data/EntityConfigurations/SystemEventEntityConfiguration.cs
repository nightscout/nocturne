using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class SystemEventEntityConfiguration : IEntityTypeConfiguration<SystemEventEntity>
{
    public void Configure(EntityTypeBuilder<SystemEventEntity> entity)
    {
        entity
            .HasIndex(e => new { e.TenantId, e.Mills })
            .HasDatabaseName("ix_system_events_tenant_mills")
            .IsDescending(false, true)
            .HasFilter("deleted_at IS NULL");

        entity
            .HasIndex(e => new { e.TenantId, e.Source, e.Mills })
            .HasDatabaseName("ix_system_events_tenant_source_mills")
            .IsDescending(false, false, true)
            .HasFilter("deleted_at IS NULL");

        // Not partial on deleted_at: a deleted event keeps its id, and one sent again revives that row.
        entity
            .HasIndex(nameof(ITenantScoped.TenantId), nameof(SystemEventEntity.OriginalId))
            .IsUnique()
            .HasDatabaseName("ix_system_events_tenant_original_id")
            .HasFilter("original_id IS NOT NULL");

        NocturneDbContext.ScopeKeyToTenant(entity);
    }
}
