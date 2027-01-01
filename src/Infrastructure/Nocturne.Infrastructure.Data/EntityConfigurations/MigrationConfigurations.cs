using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class MigrationSourceEntityConfiguration : IEntityTypeConfiguration<MigrationSourceEntity>
{
    public void Configure(EntityTypeBuilder<MigrationSourceEntity> entity)
    {
        // Sources dedupe per tenant: the identifier alone must not be unique, or tenant B
        // migrating from the same URL as tenant A would collide with (and read) A's source row.
        entity
            .HasIndex(s => new { s.TenantId, s.SourceIdentifier })
            .HasDatabaseName("ix_migration_sources_tenant_identifier")
            .IsUnique();
    }
}

internal sealed class MigrationRunEntityConfiguration : IEntityTypeConfiguration<MigrationRunEntity>
{
    public void Configure(EntityTypeBuilder<MigrationRunEntity> entity)
    {
        entity
            .HasIndex(r => r.SourceId)
            .HasDatabaseName("ix_migration_runs_source_id");

        entity
            .HasIndex(r => new { r.SourceId, r.State })
            .HasDatabaseName("ix_migration_runs_source_state");

        entity
            .HasIndex(r => r.TenantId)
            .HasDatabaseName("ix_migration_runs_tenant");
    }
}
