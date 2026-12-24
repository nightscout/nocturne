using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class ExternalNoticeMuteEntityConfiguration : IEntityTypeConfiguration<ExternalNoticeMuteEntity>
{
    public void Configure(EntityTypeBuilder<ExternalNoticeMuteEntity> entity)
    {
        entity.HasIndex(e => new { e.TenantId, e.SubjectId, e.SenderKind, e.SenderId })
            .IsUnique()
            .HasDatabaseName("ix_external_notice_mutes_tenant_subject_sender");

        entity.HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<SubjectEntity>()
            .WithMany()
            .HasForeignKey(e => e.SubjectId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
