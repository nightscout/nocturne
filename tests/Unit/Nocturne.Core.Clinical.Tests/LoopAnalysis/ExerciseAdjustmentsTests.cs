using System.Text.Json;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

[Trait("Category", "Unit")]
public class ExerciseAdjustmentsTests
{
    private const long Hour = 3_600_000;

    internal static StateSpan Span(
        StateSpanCategory category, long start, long? end, Dictionary<string, object>? metadata = null, string? state = null) => new()
    {
        Category = category,
        State = state ?? (category == StateSpanCategory.TemporaryTarget ? nameof(TemporaryTargetState.Active) : nameof(OverrideState.Custom)),
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = end is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e).UtcDateTime : null,
        Metadata = metadata,
    };

    private static AdjustmentReading Read(StateSpan span, long openEnd = 100 * Hour) =>
        ExerciseAdjustments.Read(span, openEnd)!;

    [Fact]
    public void AnAapsActivityTarget_IsNamedByItsReason()
    {
        var reading = Read(Span(StateSpanCategory.TemporaryTarget, 0, Hour,
            new() { ["reason"] = "Activity", ["targetTop"] = 140.0, ["targetBottom"] = 140.0, ["units"] = "mg/dl" }));

        reading.Identity.Should().Be(AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null));
        reading.Values.TargetLowMgdl.Should().Be(140);
        reading.Interval.Should().Be(new MillsInterval(0, Hour));
    }

    [Fact]
    public void ACustomTarget_IsIdentifiedByItsValues_InMgdl()
    {
        var reading = Read(Span(StateSpanCategory.TemporaryTarget, 0, Hour,
            new() { ["reason"] = "Custom", ["targetTop"] = 8.0, ["targetBottom"] = 8.0, ["units"] = "mmol" }));

        reading.Identity.Name.Should().BeNull();
        reading.Identity.TargetLowMgdl.Should().Be(144);
        reading.Identity.TargetHighMgdl.Should().Be(144);
        reading.Identity.InsulinPercent.Should().BeNull();
    }

    [Fact]
    public void ACancelledTarget_ASpanEndingWhereItStarts_AndOtherCategories_AreNoAdjustment()
    {
        ExerciseAdjustments.Read(Span(StateSpanCategory.TemporaryTarget, 0, Hour, state: nameof(TemporaryTargetState.Cancelled)), Hour)
            .Should().BeNull();
        ExerciseAdjustments.Read(Span(StateSpanCategory.Override, Hour, Hour), 2 * Hour).Should().BeNull();
        ExerciseAdjustments.Read(Span(StateSpanCategory.Exercise, 0, Hour), Hour).Should().BeNull();
    }

    [Fact]
    public void AnOpenSpan_EndsAtTheOpenEnd()
    {
        Read(Span(StateSpanCategory.Override, 0, null), openEnd: 3 * Hour).Interval.End.Should().Be(3 * Hour);
    }

    [Fact]
    public void LoopsTwoRecordsOfOnePreset_AreOneIdentity()
    {
        var treatment = Read(Span(StateSpanCategory.Override, 0, Hour, new()
        {
            ["collection"] = "treatments",
            ["reason"] = "\U0001F3C3 Running",
            ["insulinNeedsScaleFactor"] = 0.7,
            ["correctionRange"] = JsonSerializer.SerializeToElement(new[] { 140.0, 160.0 }),
        }));
        var deviceStatus = Read(Span(StateSpanCategory.Override, 0, Hour, new()
        {
            ["collection"] = "devicestatus",
            ["name"] = "Running",
            ["multiplier"] = 0.7,
            ["currentCorrectionRange.minValue"] = 140.0,
            ["currentCorrectionRange.maxValue"] = 160.0,
        }));

        treatment.Identity.Should().Be(deviceStatus.Identity);
        treatment.Values.Should().Be(deviceStatus.Values);
        treatment.Values.InsulinPercent.Should().Be(70);
        treatment.Values.TargetLowMgdl.Should().Be(140);
        treatment.Values.TargetHighMgdl.Should().Be(160);
    }

    [Fact]
    public void AnUnnamedOverride_IsIdentifiedByItsRangeAndInsulinPercentage()
    {
        var custom = Read(Span(StateSpanCategory.Override, 0, Hour,
            new() { ["reason"] = "Custom Override", ["insulinNeedsScaleFactor"] = 0.5, ["targetTop"] = 150.0, ["targetBottom"] = 150.0 }));
        var other = Read(Span(StateSpanCategory.Override, 0, Hour,
            new() { ["reason"] = "Custom Override", ["insulinNeedsScaleFactor"] = 0.8, ["targetTop"] = 150.0, ["targetBottom"] = 150.0 }));

        custom.Identity.Should().Be(AdjustmentIdentity.Create(AdjustmentKind.Override, null, 150m, 150m, 50m));
        custom.Identity.Should().NotBe(other.Identity);
    }

    [Fact]
    public void AnOverrideWithoutAScaleFactor_RunsAtFullInsulin()
    {
        Read(Span(StateSpanCategory.Override, 0, Hour)).Identity.InsulinPercent.Should().Be(ExerciseAdjustments.FullInsulinPercent);
    }

    [Fact]
    public void AStateThatIsNotOneOfTheCategoryStates_IsTheName()
    {
        Read(Span(StateSpanCategory.Override, 0, Hour, state: "Workout Mode")).Identity.Name.Should().Be("Workout Mode");
    }

    [Fact]
    public void Uses_CountsOverlappingSpansOfOneIdentityOnce_AndSumsTheTimeEachInstantOnce()
    {
        var running = new Dictionary<string, object> { ["name"] = "Running", ["multiplier"] = 0.7 };
        var readings = new[]
        {
            Read(Span(StateSpanCategory.Override, 0, 2 * Hour, running)),
            Read(Span(StateSpanCategory.Override, Hour, 3 * Hour, running)),
            Read(Span(StateSpanCategory.Override, 10 * Hour, 11 * Hour, running)),
            Read(Span(StateSpanCategory.TemporaryTarget, 20 * Hour, 21 * Hour, new() { ["reason"] = "Activity", ["targetTop"] = 140.0 })),
        };

        var uses = ExerciseAdjustments.Uses(readings);

        uses.Should().HaveCount(2);
        uses[0].Identity.Name.Should().Be("Running");
        uses[0].Uses.Should().Be(2);
        uses[0].DurationMs.Should().Be(4 * Hour);
        uses[0].LastStartMills.Should().Be(10 * Hour);
        uses[1].Uses.Should().Be(1);
        uses[1].DurationMs.Should().Be(Hour);
        uses[1].LastValues.TargetLowMgdl.Should().Be(140);
    }

    [Theory]
    [InlineData(AdjustmentKind.TemporaryTarget, 110, null, true)]
    [InlineData(AdjustmentKind.TemporaryTarget, 109, null, false)]
    [InlineData(AdjustmentKind.Override, 100, 90, true)]
    [InlineData(AdjustmentKind.Override, 160, 100, false)]
    [InlineData(AdjustmentKind.Override, 160, 120, false)]
    public void IsSuggested_TicksRaisedTargetsAndOverridesWithLessInsulin(
        AdjustmentKind kind, int target, int? percent, bool suggested)
    {
        var values = AdjustmentIdentity.Create(kind, null, target, target, percent);
        ExerciseAdjustments.IsSuggested(values, values).Should().Be(suggested);
    }

    [Theory]
    [InlineData("Hypo")]
    [InlineData("hypoglycemia")]
    [InlineData("\U0001F36C Hypo")]
    public void IsSuggested_NeverTicksATargetSetToTreatALow(string reason)
    {
        var reading = Read(Span(StateSpanCategory.TemporaryTarget, 0, Hour,
            new() { ["reason"] = reason, ["targetTop"] = 160.0, ["targetBottom"] = 160.0 }));

        reading.Values.TargetLowMgdl.Should().BeGreaterThanOrEqualTo(ExerciseAdjustments.RaisedTargetMgdl);
        ExerciseAdjustments.IsSuggested(reading.Identity, reading.Values).Should().BeFalse();
    }

    [Fact]
    public void IsSuggested_TicksANamedRaisedTarget()
    {
        var reading = Read(Span(StateSpanCategory.TemporaryTarget, 0, Hour,
            new() { ["reason"] = "Activity", ["targetTop"] = 140.0, ["targetBottom"] = 140.0 }));

        ExerciseAdjustments.IsSuggested(reading.Identity, reading.Values).Should().BeTrue();
    }

    [Fact]
    public void ReadAll_EndsAnOpenSpanWhereTheNextOfItsCategoryStarts()
    {
        var activity = new Dictionary<string, object> { ["reason"] = "Activity", ["targetTop"] = 140.0 };
        var eating = new Dictionary<string, object> { ["reason"] = "Eating Soon", ["targetTop"] = 90.0 };

        var readings = ExerciseAdjustments.ReadAll(
        [
            Span(StateSpanCategory.TemporaryTarget, 0, null, activity),
            Span(StateSpanCategory.TemporaryTarget, 2 * Hour, 3 * Hour, eating),
            Span(StateSpanCategory.Override, Hour, null),
        ], openEnd: 10 * Hour);

        readings.Should().HaveCount(3);
        readings.Single(r => r.Identity.Name == "Activity").Interval.Should().Be(new MillsInterval(0, 2 * Hour));
        readings.Single(r => r.Identity.Kind == AdjustmentKind.Override).Interval.Should().Be(new MillsInterval(Hour, 10 * Hour));
    }

    [Theory]
    [InlineData("Cancelled")]
    [InlineData("cancelled")]
    public void ReadAll_ATargetCancelledEarly_CountsOnlyUntilItsCancel(string cancelled)
    {
        var activity = new Dictionary<string, object> { ["reason"] = "Activity", ["targetTop"] = 140.0 };

        var readings = ExerciseAdjustments.ReadAll(
        [
            Span(StateSpanCategory.TemporaryTarget, 0, 3 * Hour, activity),
            Span(StateSpanCategory.TemporaryTarget, Hour, null, state: cancelled),
        ], openEnd: 10 * Hour);

        readings.Should().ContainSingle().Which.Interval.Should().Be(new MillsInterval(0, Hour));
    }

    [Fact]
    public void ReadAll_AnOpenSpanSupersededBeforeNow_CountsOnlyUntilItsSuccessor()
    {
        var activity = new Dictionary<string, object> { ["reason"] = "Activity", ["targetTop"] = 140.0 };

        var uses = ExerciseAdjustments.Uses(ExerciseAdjustments.ReadAll(
        [
            Span(StateSpanCategory.TemporaryTarget, 0, null, activity),
            Span(StateSpanCategory.TemporaryTarget, Hour, 2 * Hour, activity),
            Span(StateSpanCategory.TemporaryTarget, 5 * Hour, null, activity),
        ], openEnd: 100 * Hour));

        uses.Should().ContainSingle();
        uses[0].Uses.Should().Be(2);
        uses[0].DurationMs.Should().Be(2 * Hour + 95 * Hour);
    }

    [Fact]
    public void ReadAll_LoopsTwoRecordsOfOneOverride_DoNotEndEachOther()
    {
        var readings = ExerciseAdjustments.ReadAll(
        [
            Span(StateSpanCategory.Override, 0, null, new() { ["collection"] = "treatments", ["reason"] = "Running", ["insulinNeedsScaleFactor"] = 0.7 }),
            Span(StateSpanCategory.Override, 60_000, null, new() { ["collection"] = "devicestatus", ["name"] = "Running", ["multiplier"] = 0.7 }),
        ], openEnd: 2 * Hour);

        readings.Select(r => r.Interval.End).Should().Equal(2 * Hour, 2 * Hour);
    }

    [Fact]
    public void Preset_IsTheIdentityASpanOfItWouldRead()
    {
        var preset = new LoopOverridePreset
        {
            Name = "Running",
            InsulinNeedsScaleFactor = 0.7,
            TargetRange = new LoopTargetRange { MinValue = 140, MaxValue = 160 },
        };

        var identity = ExerciseAdjustments.Preset(preset, out var values);

        identity.Should().Be(Read(Span(StateSpanCategory.Override, 0, Hour, new() { ["name"] = "Running" })).Identity);
        values.InsulinPercent.Should().Be(70);
        values.TargetLowMgdl.Should().Be(140);
    }

    [Fact]
    public void Exercise_WithNothingMarked_IsTheExerciseSpansThemselves()
    {
        IReadOnlyList<MillsInterval> exercise = [new(10, 20), new(15, 30)];

        ExerciseAdjustments.Exercise(exercise, []).Should().BeSameAs(exercise);
    }

    [Fact]
    public void Exercise_AddsMarkedSpans_AndJoinsOneSessionRecordedBothWays()
    {
        IReadOnlyList<MillsInterval> exercise = [new(10, 20), new(100, 110), new(105, 120)];
        IReadOnlyList<MillsInterval> marked = [new(5, 15), new(50, 60)];

        ExerciseAdjustments.Exercise(exercise, marked).Should().Equal(
            new MillsInterval(5, 20), new MillsInterval(50, 60), new MillsInterval(100, 110), new MillsInterval(105, 120));
    }

    [Fact]
    public void ANumberNoOverrideHas_IsUnknown()
    {
        var preset = new LoopOverridePreset
        {
            Name = "Running",
            InsulinNeedsScaleFactor = 1e300,
            TargetRange = new LoopTargetRange { MinValue = 140, MaxValue = 1e300 },
        };

        ExerciseAdjustments.Preset(preset, out var values);
        var span = Read(Span(StateSpanCategory.Override, 0, Hour, new() { ["insulinNeedsScaleFactor"] = 5e28m, ["targetTop"] = decimal.MaxValue }));

        values.InsulinPercent.Should().BeNull();
        values.TargetLowMgdl.Should().Be(140);
        values.TargetHighMgdl.Should().Be(140, "a target with one known end is that number");
        span.Should().NotBeNull();
    }
}
