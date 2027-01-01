using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class CompressionLowSuggestionEntityConfiguration : IEntityTypeConfiguration<CompressionLowSuggestionEntity>
{
    public void Configure(EntityTypeBuilder<CompressionLowSuggestionEntity> entity)
    {
        entity
            .HasIndex(s => new { s.TenantId, s.NightOf })
            .HasDatabaseName("ix_compression_low_suggestions_tenant_night_of");
    }
}
