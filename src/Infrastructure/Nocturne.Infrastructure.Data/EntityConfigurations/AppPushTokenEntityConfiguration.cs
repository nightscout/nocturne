using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Core.Models.LiveActivities;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class AppPushTokenEntityConfiguration : IEntityTypeConfiguration<AppPushTokenEntity>
{
    public void Configure(EntityTypeBuilder<AppPushTokenEntity> entity)
    {
        entity.Property(e => e.LastPushAnswer).HasDefaultValue(LiveActivityAnswer.None);
        entity.Property(e => e.UnansweredStarts).HasDefaultValue(0);
        entity
            .HasIndex(e => new { e.TenantId, e.Kind, e.TokenHash })
            .HasDatabaseName("ux_app_push_tokens_tenant_kind_token")
            .IsUnique();
        entity.HasIndex(e => e.GrantId).HasDatabaseName("ix_app_push_tokens_grant");
        entity.HasIndex(e => e.SubjectId).HasDatabaseName("ix_app_push_tokens_subject");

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
