using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class StateSpanEntityConfiguration : IEntityTypeConfiguration<StateSpanEntity>
{
    public void Configure(EntityTypeBuilder<StateSpanEntity> entity)
    {
        // Every index leads with the tenant: one that does not holds the rows of every tenant, and a read of a
        // tenant whose spans are old walks the newer spans of all the others. These three are not partial on
        // deleted_at or is_duplicate, since the folds read duplicates and the history reads deleted spans.
        entity
            .HasIndex(s => new { s.TenantId, s.StartTimestamp })
            .HasDatabaseName("ix_state_spans_tenant_start_timestamp")
            .IsDescending(false, true);

        entity
            .HasIndex(s => new { s.TenantId, s.Category, s.StartTimestamp })
            .HasDatabaseName("ix_state_spans_tenant_category_start")
            .IsDescending(false, false, true);

        // The spans still running, which are few beside those that ended.
        entity
            .HasIndex([nameof(ITenantScoped.TenantId), nameof(StateSpanEntity.Category), nameof(StateSpanEntity.StartTimestamp)], "ix_state_spans_tenant_category_open")
            .HasDatabaseName("ix_state_spans_tenant_category_open")
            .IsDescending(false, false, true)
            .HasFilter("end_timestamp IS NULL");

        // Connector resume watermarks: the latest start of one data source, activity and non-activity,
        // each probing this index once per category (see StateSpanRepository.GetLatestStartAsync).
        entity
            .HasIndex(s => new { s.TenantId, s.Source, s.Category, s.StartTimestamp })
            .HasDatabaseName("ix_state_spans_tenant_source_category_start")
            .IsDescending(false, false, false, true);

        // HistoryPage's (sys_updated_at, id) order for the legacy treatment projection's state-span
        // categories, as the history index serves the V4 record tables.
        entity
            .HasIndex(s => new { s.TenantId, s.Category, s.SysUpdatedAt, s.Id })
            .HasDatabaseName("ix_state_spans_tenant_category_sys_updated_at");

        entity
            .HasIndex(s => new { s.TenantId, s.SupersededById })
            .HasDatabaseName("ix_state_spans_tenant_id_superseded_by_id");

        entity
            .HasOne<StateSpanEntity>()
            .WithMany()
            .HasForeignKey(s => new { s.TenantId, s.SupersededById })
            .OnDelete(DeleteBehavior.SetNull);

        entity
            .HasIndex(nameof(ITenantScoped.TenantId), nameof(StateSpanEntity.StartTimestamp), nameof(IIdentified.Id))
            .HasDatabaseName("ix_state_spans_tenant_visible_start_id")
            .IsDescending(false, true, true)
            .HasFilter("deleted_at IS NULL AND NOT is_duplicate");

        // StateSpanRepository.ResolveDeletedAsync looks a deleted span up by id whichever way it was
        // deleted, and both legacy-id indexes ModelConventions gives it skip a system-deleted span.
        entity
            .HasIndex([nameof(ITenantScoped.TenantId), nameof(ILegacyIdentified.LegacyId)], "ix_state_spans_tenant_legacy_id_any")
            .HasDatabaseName("ix_state_spans_tenant_legacy_id_any");

        NocturneDbContext.ScopeKeyToTenant(entity);
    }
}
