using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class ExerciseAdjustmentSettingsEntityConfiguration : IEntityTypeConfiguration<ExerciseAdjustmentSettingsEntity>
{
    public void Configure(EntityTypeBuilder<ExerciseAdjustmentSettingsEntity> entity)
    {
        entity.HasIndex(e => e.TenantId)
            .IsUnique()
            .HasDatabaseName("ix_exercise_adjustment_settings_tenant_id");

        entity.Property(e => e.NotExercise).HasDefaultValue("[]");

        entity.HasOne<TenantEntity>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
