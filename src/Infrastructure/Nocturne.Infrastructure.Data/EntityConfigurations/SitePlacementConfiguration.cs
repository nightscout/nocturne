using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class SitePlacementEntityConfiguration : IEntityTypeConfiguration<SitePlacementEntity>
{
    public void Configure(EntityTypeBuilder<SitePlacementEntity> entity)
    {
        entity.Property(e => e.Timestamp).HasColumnName("placed_at");

        entity.ToTable(t => t.HasCheckConstraint(
            "ck_site_placements_one_source",
            "(CASE WHEN device_event_id IS NULL THEN 0 ELSE 1 END) + (CASE WHEN bolus_id IS NULL THEN 0 ELSE 1 END) + (CASE WHEN basal_injection_id IS NULL THEN 0 ELSE 1 END) <= 1"));

        entity.HasOne<DeviceEventEntity>().WithMany().HasForeignKey(e => e.DeviceEventId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<BolusEntity>().WithMany().HasForeignKey(e => e.BolusId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<BasalInjectionEntity>().WithMany().HasForeignKey(e => e.BasalInjectionId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<TrackerInstanceEntity>().WithMany().HasForeignKey(e => e.TrackerInstanceId).OnDelete(DeleteBehavior.SetNull);
        entity.HasOne<PatientDeviceEntity>().WithMany().HasForeignKey(e => e.PatientDeviceId).OnDelete(DeleteBehavior.SetNull);
        entity.HasOne<DeviceEventEntity>().WithMany().HasForeignKey(e => e.ClosedByDeviceEventId).OnDelete(DeleteBehavior.SetNull);

        entity
            .HasIndex(e => new { e.TenantId, e.DeviceEventId })
            .HasDatabaseName("ux_site_placements_live_device_event")
            .IsUnique()
            .HasFilter("deleted_at IS NULL AND device_event_id IS NOT NULL");
        entity
            .HasIndex(e => new { e.TenantId, e.BolusId })
            .HasDatabaseName("ux_site_placements_live_bolus")
            .IsUnique()
            .HasFilter("deleted_at IS NULL AND bolus_id IS NOT NULL");
        entity
            .HasIndex(e => new { e.TenantId, e.BasalInjectionId })
            .HasDatabaseName("ux_site_placements_live_basal_injection")
            .IsUnique()
            .HasFilter("deleted_at IS NULL AND basal_injection_id IS NOT NULL");
    }
}
