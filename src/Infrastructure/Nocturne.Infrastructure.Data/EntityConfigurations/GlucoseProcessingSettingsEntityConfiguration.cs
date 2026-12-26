using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class GlucoseProcessingSettingsEntityConfiguration : IEntityTypeConfiguration<GlucoseProcessingSettingsEntity>
{
    public void Configure(EntityTypeBuilder<GlucoseProcessingSettingsEntity> entity)
    {
        entity.HasIndex(e => e.TenantId)
            .IsUnique()
            .HasDatabaseName("ix_glucose_processing_settings_tenant_id");

        entity.HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
