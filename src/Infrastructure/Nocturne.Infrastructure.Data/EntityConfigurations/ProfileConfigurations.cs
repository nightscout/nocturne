using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class ProfileActivationEntityConfiguration : IEntityTypeConfiguration<ProfileActivationEntity>
{
    public void Configure(EntityTypeBuilder<ProfileActivationEntity> entity)
    {
        entity
            .Property(e => e.Timestamp)
            .HasColumnName("start_timestamp");

        entity
            .HasOne<ProfileActivationEntity>()
            .WithMany()
            .HasForeignKey(e => e.RequestedActivationId)
            .OnDelete(DeleteBehavior.SetNull);

        entity
            .HasOne<DeviceEntity>()
            .WithMany()
            .HasForeignKey(e => e.DeviceId)
            .OnDelete(DeleteBehavior.SetNull);

        entity
            .HasOne<PatientDeviceEntity>()
            .WithMany()
            .HasForeignKey(e => e.PatientDeviceId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class RemoteControlRegistrationEntityConfiguration : IEntityTypeConfiguration<RemoteControlRegistrationEntity>
{
    public void Configure(EntityTypeBuilder<RemoteControlRegistrationEntity> entity)
    {
        entity.HasIndex(e => new { e.TenantId, e.DataSource })
            .IsUnique()
            .HasDatabaseName("ix_remote_control_registrations_tenant_data_source");

        entity.HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class RemoteControlChangeEntityConfiguration : IEntityTypeConfiguration<RemoteControlChangeEntity>
{
    public void Configure(EntityTypeBuilder<RemoteControlChangeEntity> entity)
    {
        entity.HasIndex(e => e.TenantId)
            .IsUnique()
            .HasDatabaseName("ix_remote_control_changes_tenant");

        entity.HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
