using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class NotificationBellMuteEntityConfiguration : IEntityTypeConfiguration<NotificationBellMuteEntity>
{
    public void Configure(EntityTypeBuilder<NotificationBellMuteEntity> entity)
    {
        entity.HasIndex(e => new { e.TenantId, e.SubjectId, e.NotificationType })
            .IsUnique()
            .HasDatabaseName("ix_notification_bell_mutes_tenant_subject_type");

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
