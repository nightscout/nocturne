using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

/// <summary>
/// The index the day owner of copied steps and heart rate is found by. It covers only the records of the connector
/// that gives an origin, so it is empty on a site that copies none.
/// </summary>
internal static class HealthOriginIndex
{
    public static void Configure<T>(EntityTypeBuilder<T> entity, string name)
        where T : class, ITenantScoped, IOriginSourced, IObservationTimestamped =>
        entity
            .HasIndex(e => new { e.TenantId, e.OriginSource, e.Timestamp })
            .IsDescending(false, false, true)
            .HasDatabaseName(name)
            .HasFilter($"deleted_at IS NULL AND data_source = '{DataSources.NocturneRemoteConnector}'");
}

internal sealed class StepCountEntityConfiguration : IEntityTypeConfiguration<StepCountEntity>
{
    public void Configure(EntityTypeBuilder<StepCountEntity> entity)
    {
        entity
            .HasIndex(s => new { s.TenantId, s.SysCreatedAt })
            .HasDatabaseName("ix_step_counts_tenant_created");

        // The activity id a heart rate or step count was decomposed from, read (tombstones included)
        // on every activity write and connector reconcile.
        entity
            .HasIndex(s => new { s.TenantId, s.OriginalId })
            .HasDatabaseName("ix_step_counts_tenant_original_id")
            .HasFilter("original_id IS NOT NULL");

        HealthOriginIndex.Configure(entity, "ix_step_counts_tenant_origin_timestamp");

        NocturneDbContext.ScopeKeyToTenant(entity);
    }
}

internal sealed class FluidIntakeEntityConfiguration : IEntityTypeConfiguration<FluidIntakeEntity>
{
    public void Configure(EntityTypeBuilder<FluidIntakeEntity> entity)
    {
        entity
            .HasIndex(f => new { f.TenantId, f.SysCreatedAt })
            .HasDatabaseName("ix_fluid_intakes_tenant_created");

        NocturneDbContext.ScopeKeyToTenant(entity);
    }
}

internal sealed class HeartRateEntityConfiguration : IEntityTypeConfiguration<HeartRateEntity>
{
    public void Configure(EntityTypeBuilder<HeartRateEntity> entity)
    {
        entity
            .HasIndex(h => new { h.TenantId, h.OriginalId })
            .HasDatabaseName("ix_heart_rates_tenant_original_id")
            .HasFilter("original_id IS NOT NULL");

        entity
            .HasIndex(h => new { h.TenantId, h.SysCreatedAt })
            .HasDatabaseName("ix_heart_rates_tenant_created");

        HealthOriginIndex.Configure(entity, "ix_heart_rates_tenant_origin_timestamp");

        NocturneDbContext.ScopeKeyToTenant(entity);
    }
}

internal sealed class BodyWeightEntityConfiguration : IEntityTypeConfiguration<BodyWeightEntity>
{
    public void Configure(EntityTypeBuilder<BodyWeightEntity> entity)
    {
        entity
            .HasIndex(b => new { b.TenantId, b.SysCreatedAt })
            .HasDatabaseName("ix_body_weights_tenant_created");

        entity
            .HasIndex(b => new { b.TenantId, b.Mills })
            .HasDatabaseName("ix_body_weights_tenant_mills");

        NocturneDbContext.ScopeKeyToTenant(entity);
    }
}
