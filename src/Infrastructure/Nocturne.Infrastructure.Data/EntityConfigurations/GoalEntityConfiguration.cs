using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Core.Models.Goals;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class GoalEntityConfiguration : IEntityTypeConfiguration<GoalEntity>
{
    public void Configure(EntityTypeBuilder<GoalEntity> entity)
    {
        entity.HasOne<GoalEntity>()
            .WithMany()
            .HasForeignKey(e => e.PreviousGoalId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasOne<SubjectEntity>()
            .WithMany()
            .HasForeignKey(e => e.ProposedBy)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasOne<SubjectEntity>()
            .WithMany()
            .HasForeignKey(e => e.AgreedBy)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasMany(e => e.Events)
            .WithOne()
            .HasForeignKey(e => e.GoalId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(e => e.TenantId);
        entity.HasIndex(e => e.PreviousGoalId);

        entity.HasIndex(e => new { e.TenantId, e.Dataset, e.Field }, "ux_goals_one_active_per_fact")
            .IsUnique()
            .HasFilter($"state = '{GoalEntity.Active}' AND deleted_at IS NULL");

        entity.ToTable(t =>
        {
            t.HasCheckConstraint("ck_goals_days", $"days BETWEEN {GoalLimits.MinDays} AND {GoalLimits.MaxDays}");
            t.HasCheckConstraint(
                "ck_goals_comparison", $"comparison IN ('{GoalEntity.AtLeast}', '{GoalEntity.AtMost}')");
            t.HasCheckConstraint(
                "ck_goals_state",
                $"state IN ('{GoalEntity.Proposed}', '{GoalEntity.Active}', '{GoalEntity.Reached}', '{GoalEntity.Retired}', '{GoalEntity.Declined}')");
            t.HasCheckConstraint(
                "ck_goals_agreed_at", $"(agreed_at IS NULL) = (state IN ('{GoalEntity.Proposed}', '{GoalEntity.Declined}'))");
            t.HasCheckConstraint(
                "ck_goals_ended_at", $"(ended_at IS NULL) = (state IN ('{GoalEntity.Proposed}', '{GoalEntity.Active}'))");
            t.HasCheckConstraint("ck_goals_value", "value >= 0");
        });
    }
}

internal sealed class GoalEventEntityConfiguration : IEntityTypeConfiguration<GoalEventEntity>
{
    public void Configure(EntityTypeBuilder<GoalEventEntity> entity)
    {
        entity.HasOne<SubjectEntity>()
            .WithMany()
            .HasForeignKey(e => e.SubjectId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasIndex(e => e.TenantId);
        entity.HasIndex(e => e.GoalId);
        entity.HasIndex(e => e.SubjectId);

        entity.HasIndex(e => e.GoalId, "ux_goal_events_one_reached")
            .IsUnique()
            .HasFilter($"kind = '{GoalEventEntity.Reached}'");

        entity.ToTable(t => t.HasCheckConstraint(
            "ck_goal_events_kind",
            $"kind IN ('{GoalEventEntity.Set}', '{GoalEventEntity.Proposed}', '{GoalEventEntity.Agreed}', '{GoalEventEntity.Declined}', '{GoalEventEntity.Reached}', '{GoalEventEntity.Retired}', '{GoalEventEntity.Replaced}')"));
    }
}

/// <summary>A goal's comparison, state and event kinds as the tables store them.</summary>
internal static class GoalColumns
{
    public static string Of(GoalComparison comparison) => comparison switch
    {
        GoalComparison.AtLeast => GoalEntity.AtLeast,
        GoalComparison.AtMost => GoalEntity.AtMost,
        _ => throw new ArgumentOutOfRangeException(nameof(comparison), comparison, null),
    };

    public static GoalComparison ComparisonOf(string comparison) => comparison switch
    {
        GoalEntity.AtLeast => GoalComparison.AtLeast,
        GoalEntity.AtMost => GoalComparison.AtMost,
        _ => throw new ArgumentOutOfRangeException(nameof(comparison), comparison, null),
    };

    public static string Of(GoalState state) => state switch
    {
        GoalState.Proposed => GoalEntity.Proposed,
        GoalState.Active => GoalEntity.Active,
        GoalState.Reached => GoalEntity.Reached,
        GoalState.Retired => GoalEntity.Retired,
        GoalState.Declined => GoalEntity.Declined,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    public static GoalState StateOf(string state) => state switch
    {
        GoalEntity.Proposed => GoalState.Proposed,
        GoalEntity.Active => GoalState.Active,
        GoalEntity.Reached => GoalState.Reached,
        GoalEntity.Retired => GoalState.Retired,
        GoalEntity.Declined => GoalState.Declined,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    public static string Of(GoalEventKind kind) => kind switch
    {
        GoalEventKind.Set => GoalEventEntity.Set,
        GoalEventKind.Proposed => GoalEventEntity.Proposed,
        GoalEventKind.Agreed => GoalEventEntity.Agreed,
        GoalEventKind.Declined => GoalEventEntity.Declined,
        GoalEventKind.Reached => GoalEventEntity.Reached,
        GoalEventKind.Retired => GoalEventEntity.Retired,
        GoalEventKind.Replaced => GoalEventEntity.Replaced,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static GoalEventKind KindOf(string kind) => kind switch
    {
        GoalEventEntity.Set => GoalEventKind.Set,
        GoalEventEntity.Proposed => GoalEventKind.Proposed,
        GoalEventEntity.Agreed => GoalEventKind.Agreed,
        GoalEventEntity.Declined => GoalEventKind.Declined,
        GoalEventEntity.Reached => GoalEventKind.Reached,
        GoalEventEntity.Retired => GoalEventKind.Retired,
        GoalEventEntity.Replaced => GoalEventKind.Replaced,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
