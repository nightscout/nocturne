using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class WidgetPushTokenEntityConfiguration : IEntityTypeConfiguration<WidgetPushTokenEntity>
{
    public void Configure(EntityTypeBuilder<WidgetPushTokenEntity> entity)
    {
        entity
            .HasIndex(e => new { e.TenantId, e.TokenHash })
            .HasDatabaseName("ux_widget_push_tokens_tenant_token")
            .IsUnique();
        entity.HasIndex(e => e.GrantId).HasDatabaseName("ix_widget_push_tokens_grant");
        entity.HasIndex(e => e.SubjectId).HasDatabaseName("ix_widget_push_tokens_subject");

        entity
            .HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
        entity
            .HasOne<SubjectEntity>()
            .WithMany()
            .HasForeignKey(e => e.SubjectId)
            .OnDelete(DeleteBehavior.Cascade);
        entity
            .HasOne<OAuthGrantEntity>()
            .WithMany()
            .HasForeignKey(e => e.GrantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
