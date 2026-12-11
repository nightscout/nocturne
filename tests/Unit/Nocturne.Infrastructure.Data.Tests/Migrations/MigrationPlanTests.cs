using System.Reflection;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// <see cref="MigrationPlan.Of"/>: each pending migration is read as its declaration says, and the
/// plan is overlap-safe only when every pending migration is declared safe.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationPlanTests
{
    [OverlapSafe]
    private sealed class AddsAColumn;

    [OverlapSafe("The previous version never reads the rows this deletes.")]
    private sealed class SafeWithAReason;

    [NotOverlapSafe("Drops a column the previous version reads.")]
    private sealed class DropsAColumn;

    private sealed class Undeclared;

    [OverlapSafe]
    [NotOverlapSafe("Both.")]
    private sealed class DeclaredBothWays;

    private static readonly UnknownMigrations None = new([], []);

    private static readonly IReadOnlyDictionary<string, TypeInfo> Migrations = new Dictionary<string, TypeInfo>
    {
        ["1_AddsAColumn"] = typeof(AddsAColumn).GetTypeInfo(),
        ["2_SafeWithAReason"] = typeof(SafeWithAReason).GetTypeInfo(),
        ["3_DropsAColumn"] = typeof(DropsAColumn).GetTypeInfo(),
        ["4_Undeclared"] = typeof(Undeclared).GetTypeInfo(),
        ["5_DeclaredBothWays"] = typeof(DeclaredBothWays).GetTypeInfo(),
    };

    [Fact]
    public void Nothing_pending_is_overlap_safe()
    {
        var plan = MigrationPlan.Of("1_AddsAColumn", [], None, Migrations);

        plan.OverlapSafe.Should().BeTrue();
        plan.Pending.Should().BeEmpty();
        plan.LastApplied.Should().Be("1_AddsAColumn");
    }

    [Fact]
    public void Migrations_declared_safe_are_overlap_safe_and_keep_their_reasons()
    {
        var plan = MigrationPlan.Of(null, ["1_AddsAColumn", "2_SafeWithAReason"], None, Migrations);

        plan.OverlapSafe.Should().BeTrue();
        plan.Pending.Should().Equal(
            new PendingMigration("1_AddsAColumn", MigrationOverlap.Safe, null),
            new PendingMigration("2_SafeWithAReason", MigrationOverlap.Safe, "The previous version never reads the rows this deletes."));
    }

    [Fact]
    public void One_migration_declared_unsafe_makes_the_plan_unsafe()
    {
        var plan = MigrationPlan.Of(null, ["1_AddsAColumn", "3_DropsAColumn"], None, Migrations);

        plan.OverlapSafe.Should().BeFalse();
        plan.Pending[1].Should().Be(
            new PendingMigration("3_DropsAColumn", MigrationOverlap.Unsafe, "Drops a column the previous version reads."));
    }

    [Fact]
    public void One_undeclared_migration_makes_the_plan_unsafe()
    {
        var plan = MigrationPlan.Of(null, ["1_AddsAColumn", "4_Undeclared"], None, Migrations);

        plan.OverlapSafe.Should().BeFalse();
        plan.Pending[1].Should().Be(new PendingMigration("4_Undeclared", MigrationOverlap.Undeclared, null));
    }

    [Fact]
    public void A_database_a_newer_build_migrated_is_not_overlap_safe_even_with_nothing_pending()
    {
        var plan = MigrationPlan.Of("9_FromANewerBuild", [], new UnknownMigrations(["9_FromANewerBuild"], []), Migrations);

        plan.OverlapSafe.Should().BeFalse("this build's plan and its migrate do not apply to a newer schema");
        plan.UnknownApplied.Should().Equal("9_FromANewerBuild");
    }

    [Fact]
    public void A_migration_that_left_the_code_is_listed_and_does_not_change_the_answer()
    {
        var plan = MigrationPlan.Of("1_AddsAColumn", [], new UnknownMigrations([], ["0_Folded"]), Migrations);

        plan.OverlapSafe.Should().BeTrue("only a newer build's migration makes this build's plan not apply");
        plan.RemovedApplied.Should().Equal("0_Folded");
    }

    [Fact]
    public void Only_a_migration_declared_safe_and_not_unsafe_is_declared_safe()
    {
        MigrationPlan.IsDeclaredSafe(Migrations["1_AddsAColumn"]).Should().BeTrue();
        MigrationPlan.IsDeclaredSafe(Migrations["3_DropsAColumn"]).Should().BeFalse();
        MigrationPlan.IsDeclaredSafe(Migrations["4_Undeclared"]).Should().BeFalse();
        var both = () => MigrationPlan.IsDeclaredSafe(Migrations["5_DeclaredBothWays"]);
        both.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_migration_declared_both_ways_is_refused()
    {
        var read = () => MigrationPlan.Of(null, ["5_DeclaredBothWays"], None, Migrations);

        read.Should().Throw<InvalidOperationException>().WithMessage("5_DeclaredBothWays*both*");
    }
}
