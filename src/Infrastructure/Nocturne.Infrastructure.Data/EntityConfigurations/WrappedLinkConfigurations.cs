using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class WrappedLinkEntityConfiguration : IEntityTypeConfiguration<WrappedLinkEntity>
{
    public void Configure(EntityTypeBuilder<WrappedLinkEntity> entity)
    {
        entity.HasOne<SubjectEntity>()
            .WithMany()
            .HasForeignKey(e => e.CreatedBySubjectId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<SubjectEntity>()
            .WithMany()
            .HasForeignKey(e => e.RevokedBySubjectId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasMany(e => e.Images)
            .WithOne()
            .HasForeignKey(i => i.LinkId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(e => new { e.TenantId, e.Year }).HasDatabaseName("ix_wrapped_links_tenant_year");

        // One live link per person, year and story or slide; a story's null slide counts as one value.
        entity.HasIndex(e => new { e.TenantId, e.CreatedBySubjectId, e.Year, e.Kind, e.SlideKind })
            .IsUnique()
            .AreNullsDistinct(false)
            .HasFilter("revoked_at IS NULL")
            .HasDatabaseName("ux_wrapped_links_live");

        entity.ToTable(t =>
        {
            t.HasCheckConstraint(
                "ck_wrapped_links_kind",
                $"(kind = '{WrappedLinkEntity.StoryKind}' AND slide_kind IS NULL) OR (kind = '{WrappedLinkEntity.CardKind}' AND slide_kind IS NOT NULL)");
            t.HasCheckConstraint("ck_wrapped_links_revoked", "revoked_at IS NOT NULL OR payload IS NOT NULL");
        });
    }
}

internal sealed class WrappedLinkImageEntityConfiguration : IEntityTypeConfiguration<WrappedLinkImageEntity>
{
    public void Configure(EntityTypeBuilder<WrappedLinkImageEntity> entity)
    {
        entity.HasKey(i => new { i.LinkId, i.Format });

        entity.ToTable(t => t.HasCheckConstraint(
            "ck_wrapped_link_images_format",
            $"format IN ('{WrappedLinkImageEntity.CardFormat}', '{WrappedLinkImageEntity.PreviewFormat}')"));
    }
}

internal sealed class WrappedLinkRouteEntityConfiguration : IEntityTypeConfiguration<WrappedLinkRouteEntity>
{
    public void Configure(EntityTypeBuilder<WrappedLinkRouteEntity> entity)
    {
        entity.HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(r => r.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<WrappedLinkEntity>()
            .WithMany()
            .HasForeignKey(r => r.LinkId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(r => r.LinkId).IsUnique().HasDatabaseName("ux_wrapped_link_routes_link");
        entity.HasIndex(r => r.ExpiresAt).HasDatabaseName("ix_wrapped_link_routes_expires_at");
    }
}
