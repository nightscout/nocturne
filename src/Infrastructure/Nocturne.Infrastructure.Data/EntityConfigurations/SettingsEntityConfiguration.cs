using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class SettingsEntityConfiguration : IEntityTypeConfiguration<SettingsEntity>
{
    public void Configure(EntityTypeBuilder<SettingsEntity> entity)
    {
        entity
            .HasIndex(s => new { s.TenantId, s.Key })
            .HasDatabaseName("ix_settings_tenant_id_key")
            .IsUnique(); // Settings keys should be unique per tenant

        NocturneDbContext.ScopeKeyToTenant(entity);

        entity.Property(s => s.IsActive).HasDefaultValue(true);
    }
}
