using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class AidConfigurationEntityConfiguration : IEntityTypeConfiguration<AidConfigurationEntity>
{
    public void Configure(EntityTypeBuilder<AidConfigurationEntity> entity)
    {
        entity.Property(e => e.Source).HasConversion<string>();

        entity.HasIndex(e => new { e.TenantId, e.StartTimestamp })
            .IsUnique()
            .HasDatabaseName("ux_aid_configurations_tenant_start");

        entity.HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
