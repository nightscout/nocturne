using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class ConnectorUnreadRecordEntityConfiguration : IEntityTypeConfiguration<ConnectorUnreadRecordEntity>
{
    public void Configure(EntityTypeBuilder<ConnectorUnreadRecordEntity> entity)
    {
        entity.Property(e => e.Kind).HasConversion<string>();

        entity
            .HasOne(e => e.ConnectorConfiguration)
            .WithMany()
            .HasForeignKey(e => e.ConnectorConfigurationId)
            .OnDelete(DeleteBehavior.Cascade);

        entity
            .HasIndex(e => new { e.ConnectorConfigurationId, e.RecordKey })
            .HasDatabaseName("ux_connector_unread_records_configuration_key")
            .IsUnique();

        entity
            .HasIndex(e => e.TenantId)
            .HasDatabaseName("ix_connector_unread_records_tenant_id");
    }
}
