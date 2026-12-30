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
    public void ACalculationIsMadeForTheDoseOfItsOwnUploadElseForTheMainOne()
    {
        var correlation = Guid.CreateVersion7();
        Bolus main = new() { Id = Guid.CreateVersion7(), CorrelationId = correlation, LegacyId = "main", Insulin = 5 };
        Bolus extra = new() { Id = Guid.CreateVersion7(), CorrelationId = correlation, LegacyId = "extra", Insulin = 1 };
        CarbIntake carbs = new() { Id = Guid.CreateVersion7(), CorrelationId = correlation, LegacyId = "carbs", Carbs = 40 };
        Bolus other = new() { Id = Guid.CreateVersion7(), CorrelationId = Guid.CreateVersion7(), LegacyId = "other", Insulin = 9 };
        IV4Record[] doses = [carbs, extra, main, other];

        BolusCalculation Of(string? legacyId) => new() { CorrelationId = correlation, LegacyId = legacyId };

        LegacyTreatmentTables.DoseOf(Of("extra"), doses).Should().BeSameAs(extra);
        LegacyTreatmentTables.DoseOf(Of("carbs"), doses).Should().BeSameAs(carbs);
        LegacyTreatmentTables.DoseOf(Of("other"), doses).Should().BeSameAs(main);
        LegacyTreatmentTables.DoseOf(Of(null), [carbs]).Should().BeSameAs(carbs);
        LegacyTreatmentTables.DoseOf(new BolusCalculation(), doses).Should().BeNull();
    }

    [Fact]
    public void ADoseOfSeveralCalculationsIsServedOnceWithTheFirst()
    {
        var correlation = Guid.CreateVersion7();
        var bolus = new Bolus { Id = Guid.CreateVersion7(), CorrelationId = correlation, Insulin = 2 };
        BolusCalculation[] calculations =
        [
            new() { Id = new Guid(1, 0, 0, new byte[8]), CorrelationId = correlation, CarbRatio = 8, CarbInput = 20 },
            new() { Id = new Guid(2, 0, 0, new byte[8]), CorrelationId = correlation, CarbRatio = 9, CarbInput = 20 },
        ];

        var served = LegacyTreatmentTables.AssembleWritten([calculations[1], bolus, calculations[0]]).Should().ContainSingle().Subject;

        (served.RecordId, served.CR, served.Carbs).Should().Be((bolus.Id, 8d, (double?)null));
    }

    [Fact]
    public void AMealWhoseBolusHasNoKeyIsServedWithTheNotesOfItsCarbs()
    {
        var correlation = Guid.CreateVersion7();
        const string key = "65f000000000000000000d01";

        var meal = LegacyTreatmentTables.AssembleWritten(
        [
            new Bolus { Id = Guid.CreateVersion7(), CorrelationId = correlation, Insulin = 3 },
            new CarbIntake { Id = Guid.CreateVersion7(), CorrelationId = correlation, LegacyId = key, Carbs = 30 },
            new Note { Id = Guid.CreateVersion7(), LegacyId = key, Text = "pizza" },
        ]).Should().ContainSingle().Subject;

        (meal.Insulin, meal.Carbs, meal.Notes).Should().Be((3d, 30d, "pizza"));
    }

    [Fact]
    public void ADoseKeepsItsComboAmountsBesideACalculationWithoutThem_AndItsOwnPreBolus()
    {
        var correlation = Guid.CreateVersion7();
        var uploaded = new Treatment { Insulin = 2, EnteredInsulin = 4, SplitNow = 50, SplitExt = 50, PreBolus = 15 };
        var bolus = new Bolus
        {
            Id = Guid.CreateVersion7(), CorrelationId = correlation, Insulin = 2,
            AdditionalProperties = TreatmentUploadedPreBolus.AddTo(BolusUploadedFields.Keep(null, uploaded), uploaded),
        };
        var calculation = new BolusCalculation { Id = Guid.CreateVersion7(), CorrelationId = correlation, PreBolus = 10 };

        var served = LegacyTreatmentTables.AssembleWritten([bolus, calculation]).Should().ContainSingle().Subject;

        (served.EnteredInsulin, served.SplitNow, served.SplitExt, served.PreBolus).Should().Be((4d, 50d, 50d, 15d));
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
    public void TheLookupsAreEveryTableInItsOrderWithTheSpanTablesAsOne()
    {
        LegacyTreatmentTables.Lookups
            .SelectMany<ILegacyTreatmentLookup, ILegacyTreatmentLookup>(lookup =>
                lookup == LegacyTreatmentTables.StateSpanLookup ? LegacyTreatmentTables.StateSpanTables : [lookup])
            .Should().Equal(LegacyTreatmentTables.All);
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

        foreach (var table in LegacyTreatmentTables.All.Concat(LegacyTreatmentTables.Lookups))
        {
            var sql = table.AtQuery(context, instants).ToQueryString();

            sql.Should().Contain("= ANY (", table.RecordType);
            sql.Should().NotContain("ROW_NUMBER", table.RecordType);
            sql.Should().NotContain("LATERAL", table.RecordType);
        }
    }

    /// <summary>AAPS sends the carbs and the insulin of a meal as two treatments, and either can be the flagged one.</summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(null, true)]
    public void A_meal_is_served_with_the_flag_that_either_half_was_uploaded_with(bool? bolusFlag, bool? carbsFlag)
    {
        var meal = Guid.CreateVersion7();
        var bolus = TreatmentDecomposer.MapToBolus(
            new Treatment { Id = "bolus", EventType = "Meal Bolus", Insulin = 2, Mills = 1_700_000_000_000, IsAnnouncement = bolusFlag }, meal);
        var carbs = TreatmentDecomposer.MapToCarbIntake(
            new Treatment { Id = "carbs", EventType = "Meal Bolus", Carbs = 30, Mills = 1_700_000_000_000, IsAnnouncement = carbsFlag }, meal);

        LegacyTreatmentTables.AssembleWritten([bolus, carbs]).Should().ContainSingle().Which.IsAnnouncement.Should().BeTrue();
    }
}
