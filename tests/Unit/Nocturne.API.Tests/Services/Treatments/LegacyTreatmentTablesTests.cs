using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

public class LegacyTreatmentTablesTests
{
    [Theory]
    [InlineData("meal", "meal", "phone", false)]
    [InlineData(null, null, "phone", true)]
    [InlineData("meal", "carbs", "phone", true)]
    [InlineData("meal", "meal", "pump-connector", true)]
    public void AMeal_JoinsRecords_UnlessBothHalvesAreOfOneUpload(string? bolusId, string? carbsId, string source, bool joins)
    {
        var group = Guid.CreateVersion7();
        var at = new DateTime(2026, 9, 30, 10, 0, 0, DateTimeKind.Utc);

        LegacyTreatmentTables.AssembleWritten(
            [
                new Bolus { Id = Guid.CreateVersion7(), LegacyId = bolusId, Timestamp = at, Insulin = 2, CorrelationId = group, DataSource = source },
                new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = carbsId, Timestamp = at, Carbs = 24, CorrelationId = group, DataSource = "phone" },
            ])
            .Should().ContainSingle().Which.JoinsRecords.Should().Be(joins);
    }

    [Fact]
    public void ByServedPrecedence_HoldsEveryKeyedTableOnce()
    {
        var keyed = LegacyTreatmentTables.All.OfType<ILegacyKeyedTreatmentTable>().ToList();

        LegacyTreatmentTables.ByServedPrecedence.Should().HaveCount(keyed.Count);
        LegacyTreatmentTables.ByServedPrecedence.ToHashSet().SetEquals(keyed).Should().BeTrue();
    }

    [Fact]
    public void ByCorrelationPrecedence_HoldsEveryKeyedTableOnce()
    {
        var keyed = LegacyTreatmentTables.All.OfType<ILegacyKeyedTreatmentTable>().ToList();

        LegacyTreatmentTables.ByCorrelationPrecedence.Should().HaveCount(keyed.Count);
        LegacyTreatmentTables.ByCorrelationPrecedence.ToHashSet().SetEquals(keyed).Should().BeTrue();
    }

    [Fact]
    public void ACorrelationIsTakenFromABolusBeforeABolusCalculationBeforeADeviceEvent()
    {
        LegacyTreatmentTables.ByCorrelationPrecedence.Select(table => table.Model).Should().Equal(
            typeof(Bolus), typeof(CarbIntake), typeof(BGCheck), typeof(Note), typeof(BolusCalculation),
            typeof(DeviceEvent), typeof(TempBasal), typeof(ProfileActivation));
    }

    [Fact]
    public void AModelNoKeyedTableReadsSortsAfterEveryKeyedTable()
    {
        LegacyTreatmentTables.CorrelationRank(typeof(StateSpan))
            .Should().BeGreaterThan(LegacyTreatmentTables.CorrelationRank(typeof(ProfileActivation)));
    }

    [Fact]
    public void TheDecomposedTablesAndTheKeyedTablesHoldTheSameModels()
    {
        var keyed = LegacyTreatmentTables.All.OfType<ILegacyKeyedTreatmentTable>().Select(table => table.Model);

        DecomposedTreatmentTables.All.Select(table => table.Model)
            .Should().BeEquivalentTo(keyed, "a decomposed table with no keyed table is never read back as stored, and the reverse is never written");
    }

    [Fact]
    public void All_OnlyStateSpanTablesAreUnkeyed()
    {
        LegacyTreatmentTables.All.Where(table => table is not ILegacyKeyedTreatmentTable).ToHashSet()
            .SetEquals(LegacyTreatmentTables.StateSpanTables).Should().BeTrue();
    }

    [Fact]
    public void TheSpanBackedTreatmentCategoriesAreTheOverrideExerciseTemporaryTargetAndLoopSuspensionSpans()
    {
        StateSpanCategories.TreatmentSpans.Should().Equal(
            StateSpanCategory.Override, StateSpanCategory.Exercise, StateSpanCategory.TemporaryTarget,
            StateSpanCategory.LoopSuspension);
    }

    [Fact]
    public void EverySpanBackedTreatmentCategoryHasOneLegacyTableAndOneKeyName()
    {
        LegacyTreatmentTables.StateSpanTableDefinitions.Select(table => table.Category)
            .Should().BeEquivalentTo(StateSpanCategories.TreatmentSpans, "a definition outside the list is never served");
        LegacyTreatmentTables.StateSpanTables.Select(table => table.Category)
            .Should().Equal(StateSpanCategories.TreatmentSpans);
        DecomposedTreatmentKeys.TreatmentSpanCategories
            .Should().Equal(StateSpanCategories.TreatmentSpans.Select(c => c.ToString()));
    }

    [Theory]
    [InlineData(StateSpanCategory.Override, "t1", true)]
    [InlineData(StateSpanCategory.TemporaryTarget, "t1", true)]
    [InlineData(StateSpanCategory.Exercise, "t1", true)]
    [InlineData(StateSpanCategory.LoopSuspension, "t1", true)]
    [InlineData(StateSpanCategory.Override, null, false)]
    [InlineData(StateSpanCategory.PumpMode, "t1", false)]
    public void ServesStateSpan_IsTheServedCategoriesOfSpansWrittenFromATreatment(
        StateSpanCategory category, string? originalId, bool served)
    {
        LegacyTreatmentTables.ServesStateSpan(new StateSpan { Category = category, OriginalId = originalId })
            .Should().Be(served);
    }

    [Fact]
    public void AProfileSwitchIsServedWithItsDataSource()
    {
        var activation = new ProfileActivation
        {
            Id = Guid.CreateVersion7(), Timestamp = DateTime.UtcNow, LegacyId = "switch-1", DataSource = "nightscout-connector",
        };

        LegacyTreatmentTables.ProjectProfileActivation(activation).DataSource.Should().Be("nightscout-connector");
    }

    [Theory]
    [InlineData("Cancelled", 0)]
    [InlineData("cancelled", 0)]
    [InlineData("CaNcElLeD", 0)]
    [InlineData("Active", 30)]
    [InlineData("active", 30)]
    public void ATemporaryTargetIsServedWithNoDuration_WhenItsStateIsCancelledInAnyCase(string state, double minutes)
    {
        var start = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        var table = LegacyTreatmentTables.StateSpanTables.Single(t => t.Category == StateSpanCategory.TemporaryTarget);

        var treatment = table.Project(
            new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = nameof(StateSpanCategory.TemporaryTarget),
                State = state,
                StartTimestamp = start,
                EndTimestamp = start.AddMinutes(30),
                LegacyId = "6553c6b1a4d3c1c7e8f00001",
                MetadataJson = """{"utcOffset":0,"targetTop":120,"targetBottom":100}""",
            },
            CarbFoodIndex.Empty);

        treatment.Duration.Should().Be(minutes);
    }

    [Fact]
    public void TheOpenSpansQueryReadsACancelledStateInAnyCaseInSql()
    {
        using var context = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql("Host=unused").Options)
        {
            TenantId = Guid.NewGuid(),
        };

        var sql = LegacyTreatmentTables.OpenStateSpansFromSource(context, "nightscout-connector", DateTime.UtcNow).ToQueryString();

        sql.Should().Contain("lower(").And.Contain("'cancelled'");
        sql.Should().NotContain("'Cancelled'");
    }

    [Fact]
    public void EveryTableReadsItsInstantsAsOneIndexableAnyNotAWindowOverItsWholeTable()
    {
        using var context = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql("Host=unused").Options)
        {
            TenantId = Guid.NewGuid(),
        };
        var instants = new[] { DateTime.UtcNow, DateTime.UtcNow.AddMinutes(1) };

        foreach (var table in LegacyTreatmentTables.All)
        {
            var sql = table.AtQuery(context, instants).ToQueryString();

            sql.Should().Contain("= ANY (", table.RecordType);
            sql.Should().NotContain("ROW_NUMBER", table.RecordType);
            sql.Should().NotContain("LATERAL", table.RecordType);
        }
    }
}
