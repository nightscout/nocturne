using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class InsulinActionTimesTests
{
    private const long Hour = 3_600_000;
    private static readonly long From = new DateTimeOffset(2026, 6, 9, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly long To = From + 48 * Hour;
    private static readonly TimeZoneInfo Adelaide = TimeZoneInfo.FindSystemTimeZoneById("Australia/Adelaide");

    private static TherapySegment Segment(long startHours, long endHours, double? dia) =>
        new(From + startHours * Hour, From + endHours * Hour,
            new TherapySnapshot(dia, 30.0, null, null, 0, null, null));

    private static readonly TherapyTimeline ThreeHours = new([Segment(-48, 100, 3.0)]);

    private static (long, double, TreatmentInsulinContext?) Bolus(long hours, TreatmentInsulinContext? context, double units = 2) =>
        (From + hours * Hour, units, context);

    private static SettingsEvidenceInsulinAction Of(
        IEnumerable<(long, double, TreatmentInsulinContext?)>? boluses = null,
        IEnumerable<(long, TreatmentInsulinContext?)>? tempBasals = null,
        IEnumerable<IobCobTick>? ticks = null,
        TherapyTimeline? timeline = null,
        TimeZoneInfo? zone = null) =>
        InsulinActionTimes.Of(boluses ?? [], tempBasals ?? [], ticks ?? [], timeline ?? ThreeHours, From, To, zone ?? TimeZoneInfo.Utc);

    [Fact]
    public void ARecordsOwnDia_IsTheOneItsCurveRanFor_NotTheSettings()
    {
        var action = Of(boluses:
        [
            Bolus(1, new TreatmentInsulinContext { Dia = 5 }),
            Bolus(2, new TreatmentInsulinContext { Dia = 5 }),
            Bolus(3, new TreatmentInsulinContext { Dia = 3, Peak = 55 }),
            Bolus(4, null),
        ]);

        action.OwnDias.Should().BeEquivalentTo(
            [new SettingsEvidenceOwnDia { Hours = 5, Boluses = 3, TempBasals = 0 }],
            "a record with a peak runs on the exponential curve, whose DIA is raised to five hours");
        action.SettingsDiaBoluses.Should().Be(1);
    }

    [Fact]
    public void OwnDia_AgreesWithTheCurveTheCalculatorRuns()
    {
        foreach (var context in new TreatmentInsulinContext?[]
                 {
                     null, new() { Dia = 0 }, new() { Dia = 4.5 }, new() { Dia = 3, Peak = 55 }, new() { Dia = 7, Peak = 75 },
                 })
        {
            var own = InsulinActionTimes.OwnDia(context);
            IobCalculator.CurveDia(context, 3.0).Should().Be(own ?? 3.0, "a record with no DIA of its own takes the settings' DIA");
        }
    }

    [Fact]
    public void TempBasals_AreCountedBesideTheBoluses()
    {
        var action = Of(
            boluses: [Bolus(1, new TreatmentInsulinContext { Dia = 4 })],
            tempBasals: [(From + Hour, new TreatmentInsulinContext { Dia = 4 }), (From + 2 * Hour, null)]);

        action.OwnDias.Should().BeEquivalentTo([new SettingsEvidenceOwnDia { Hours = 4, Boluses = 1, TempBasals = 1 }]);
        action.SettingsDiaTempBasals.Should().Be(1);
        action.SettingsDiaBoluses.Should().Be(0);
    }

    [Fact]
    public void RecordsOutsideTheRange_AndBolusesWithNoInsulin_AreNotCounted()
    {
        var action = Of(boluses: [Bolus(-1, null), Bolus(48, null), Bolus(1, null, units: 0), Bolus(0, null)]);

        action.SettingsDiaBoluses.Should().Be(1);

        var temps = Of(tempBasals: [(From - 1, null), (From, null), (From + Hour, null), (To, null)]);
        (temps.SettingsDiaTempBasals, temps.SettingsDiaBoluses).Should().Be((2, 0));
    }

    [Fact]
    public void ARangeReadPartlyFromADevice_NamesBothSources() =>
        Of(ticks:
            [
                new IobCobTick(From, 1.2, IobCobSource.Device, 0, IobCobSource.Device),
                new IobCobTick(From + Hour, 0.4, IobCobSource.Calculated, 0, IobCobSource.Calculated),
            ])
            .Should().BeEquivalentTo(new { DeviceIob = true, CalculatedIob = true }, o => o.ExcludingMissingMembers());

    [Fact]
    public void WhereIobCameFrom_IsReadOffTheTicksInTheRangeWithAValue()
    {
        Of(ticks: [new IobCobTick(From + Hour, 1.2, IobCobSource.Device, 0, IobCobSource.Device)])
            .Should().BeEquivalentTo(new { DeviceIob = true, CalculatedIob = false }, o => o.ExcludingMissingMembers());
        Of(ticks:
            [
                new IobCobTick(From - Hour, 1.2, IobCobSource.Device, 0, IobCobSource.Device),
                new IobCobTick(From + Hour, 0.4, IobCobSource.Calculated, 0, IobCobSource.Calculated),
                new IobCobTick(From + 2 * Hour, null, IobCobSource.Device, 0, IobCobSource.Device),
            ])
            .Should().BeEquivalentTo(new { DeviceIob = false, CalculatedIob = true }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void SettingsDias_JoinNeighbouringSegmentsWithTheSameDia_AndClipToTheRange()
    {
        var timeline = new TherapyTimeline([Segment(-48, -3, 7.0), Segment(-3, 10, 5.0), Segment(10, 20, 5.0), Segment(20, 30, 6.0), Segment(30, 100, null)]);

        Of(timeline: timeline).SettingsDias.Select(s => (s.From, s.To, s.Hours)).Should().Equal(
            ((From).ToUtcDateTime(), (From + 20 * Hour).ToUtcDateTime(), (double?)5.0),
            ((From + 20 * Hour).ToUtcDateTime(), (From + 30 * Hour).ToUtcDateTime(), (double?)6.0),
            ((From + 30 * Hour).ToUtcDateTime(), To.ToUtcDateTime(), (double?)null));
    }

    [Fact]
    public void SettingsDias_CarryTheLocalDateAndTimeOfEachEnd()
    {
        var timeline = new TherapyTimeline([Segment(-48, 10, 5.0), Segment(10, 100, 6.0)]);

        var spans = Of(timeline: timeline, zone: Adelaide).SettingsDias;

        spans[0].Should().BeEquivalentTo(new { FromDate = "2026-06-09", FromTime = "09:30", ToDate = "2026-06-09", ToTime = "19:30" });
        spans[1].Should().BeEquivalentTo(new { FromDate = "2026-06-09", FromTime = "19:30", ToDate = "2026-06-11", ToTime = "09:30" });
    }
}
