using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class PlatformSettingsEntityConfiguration : IEntityTypeConfiguration<PlatformSettingsEntity>
{
    public void Configure(EntityTypeBuilder<PlatformSettingsEntity> entity)
    {
        entity
            .HasIndex(ps => ps.Category)
            .HasDatabaseName("ix_platform_settings_category")
            .IsUnique();
    }
}

internal sealed class PlatformPolicyEntityConfiguration : IEntityTypeConfiguration<PlatformPolicyEntity>
{
    public void Configure(EntityTypeBuilder<PlatformPolicyEntity> entity)
    {
        entity
            .Property(p => p.Id)
            .ValueGeneratedNever();

        entity
            .Property(p => p.RestrictTeamCreationToAdmins)
            .HasDefaultValue(false);

        entity
            .Property(p => p.PeerPolicy)
            .HasConversion<string>()
            .HasDefaultValue(PeerPolicy.Open);
    }
}

internal sealed class OwnerNoticeEntityConfiguration : IEntityTypeConfiguration<OwnerNoticeEntity>
{
    public void Configure(EntityTypeBuilder<OwnerNoticeEntity> entity)
    {
        entity
            .HasIndex(n => new { n.Kind, n.Version, n.TenantId, n.SubjectId })
            .HasDatabaseName("ux_owner_notices_kind_version_tenant_subject")
            .IsUnique();

        entity
            .HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(n => n.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ExternalNotificationEntityConfiguration : IEntityTypeConfiguration<ExternalNotificationEntity>
{
    public void Configure(EntityTypeBuilder<ExternalNotificationEntity> entity)
    {
        entity
            .HasIndex(n => new { n.SenderKind, n.SenderId, n.TenantId, n.SubjectId, n.Key })
            .HasDatabaseName("ux_external_notifications_sender_tenant_subject_key")
            .IsUnique();

        entity
            .HasIndex(n => new { n.SenderKind, n.SenderId, n.TenantId, n.SysCreatedAt })
            .HasDatabaseName("ix_external_notifications_sender_tenant_created");

        entity
            .HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(n => n.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class InstanceKeyCheckEntityConfiguration : IEntityTypeConfiguration<InstanceKeyCheckEntity>
{
    public void Configure(EntityTypeBuilder<InstanceKeyCheckEntity> entity)
    {
        entity
            .Property(c => c.Id)
            .ValueGeneratedNever();
    }
}

internal sealed class UsageReportStateEntityConfiguration : IEntityTypeConfiguration<UsageReportStateEntity>
{
    public void Configure(EntityTypeBuilder<UsageReportStateEntity> entity)
    {
        entity
            .Property(s => s.Id)
            .ValueGeneratedNever();
    }
}

internal sealed class PageViewCountEntityConfiguration : IEntityTypeConfiguration<PageViewCountEntity>
{
    public void Configure(EntityTypeBuilder<PageViewCountEntity> entity)
    {
        entity
            .HasKey(c => new { c.Date, c.RouteId })
            .HasName("pk_page_view_counts");
    }
}
