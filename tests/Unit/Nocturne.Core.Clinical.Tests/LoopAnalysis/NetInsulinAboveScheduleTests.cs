using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class NetInsulinAboveScheduleTests
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private static readonly DateTime T0 = new(2024, 6, 3, 10, 0, 0, DateTimeKind.Utc);
    private static readonly long T0Mills = new DateTimeOffset(T0).ToUnixTimeMilliseconds();

    private static TempBasal Temp(int startMinute, int? durationMinutes, double? rate, TempBasalOrigin origin = TempBasalOrigin.Algorithm) => new()
    {
        StartTimestamp = T0.AddMinutes(startMinute),
        EndTimestamp = durationMinutes is { } d ? T0.AddMinutes(startMinute + d) : null,
        Rate = rate,
        Origin = origin,
        Device = "pump",
    };

    [Fact]
    public void OverlappingAlgorithmTemps_EachEndsWhereTheNextStarts()
    {
        var (clipped, evidence) = NetInsulinAboveSchedule.ClipTempBasals(
            [Temp(0, 30, 2.0), Temp(5, 30, 0.0)], PumpSuspensions.None, T0Mills + Hour);

        clipped.Select(t => t.EndTimestamp).Should().Equal(T0.AddMinutes(5), T0.AddMinutes(35));
        evidence.Recorded.Intervals.Should().Equal(new MillsInterval(T0Mills, T0Mills + 35 * Minute));
        evidence.Unknown.IsEmpty.Should().BeTrue();

        // The series IBasalSeriesBuilder builds from the clipped temps: one point per temp.
        var delivered = NetInsulinAboveSchedule.DeliveredFromSeries(
            [Point(0, 2.0, BasalDeliveryOrigin.Algorithm), Point(5, 0.0, BasalDeliveryOrigin.Algorithm)],
            T0Mills + 35 * Minute, evidence);
        var net = new NetInsulinAboveSchedule(delivered, [new(T0Mills, T0Mills + Hour, 1.0)], [])
            .Over(T0Mills, T0Mills + Hour);

        net.AlgorithmTemp.Should().BeApproximately(1.0 / 12 - 0.5, 1e-9, "+1 U/h for 5 min, then a zero-temp for 30");
        net.NetLoopCorrection.Should().BeApproximately(1.0 / 12 - 0.5, 1e-9);
        net.CoveredMs.Should().Be(35 * Minute, "past the last temp there is no delivery record");
    }

    [Fact]
    public void MirrorOverlappingTheLoop_CountsOnlyWhereTheLoopIsSilent()
    {
        var loop = Enumerable.Range(0, 6).Select(i => Temp(5 * i, 5, 2.0)).ToList();
        foreach (var tb in loop)
            tb.OriginEvidence = TempBasalOriginEvidence.Snapshot;
        var mirror = new[] { Temp(10, 30, 3.0), Temp(40, 10, 3.0) };
        foreach (var tb in mirror)
            tb.Device = "tidepool";

        var (clipped, evidence) = NetInsulinAboveSchedule.ClipTempBasals([.. mirror, .. loop], PumpSuspensions.None, T0Mills + Hour);

        clipped.Where(t => t.Device == "tidepool").Select(t => (t.StartTimestamp, t.EndTimestamp)).Should().Equal(
            (T0.AddMinutes(30), T0.AddMinutes(40)),
            (T0.AddMinutes(40), T0.AddMinutes(50)));
        evidence.Recorded.Intervals.Should().Equal(new MillsInterval(T0Mills, T0Mills + 50 * Minute));

        // The series IBasalSeriesBuilder builds from the clipped temps: one point per temp.
        var delivered = NetInsulinAboveSchedule.DeliveredFromSeries(
            clipped.Select(t => new BasalPoint { Timestamp = t.StartMills, Rate = t.Rate!.Value, Origin = BasalDeliveryOrigin.Algorithm }),
            T0Mills + Hour, evidence);
        var net = new NetInsulinAboveSchedule(delivered, [new(T0Mills, T0Mills + Hour, 1.0)], [])
            .Over(T0Mills, T0Mills + Hour);

        net.AlgorithmTemp.Should().BeApproximately(0.5 + 2.0 / 3, 1e-9,
            "+1 U/h from the loop for 30 min, then +2 U/h from the mirror for the 20 min the loop is silent");
        net.CoveredMs.Should().Be(50 * Minute);
    }

    [Fact]
    public void ClippedTemps_KeepTheirResolvedEvidenceAndSetter()
    {
        var setter = Guid.NewGuid();
        var corroborated = Temp(0, 30, 2.0);
        corroborated.OriginEvidence = TempBasalOriginEvidence.Snapshot;
        corroborated.ApsSnapshotId = setter;
        var defaulted = Temp(30, 30, 1.0);
        defaulted.App = "Trio";

        var (clipped, _) = NetInsulinAboveSchedule.ClipTempBasals([corroborated, defaulted], PumpSuspensions.None, T0Mills + Hour);

        clipped.Select(t => t.OriginEvidence).Should().Equal(TempBasalOriginEvidence.Snapshot, TempBasalOriginEvidence.Uploader);
        clipped.Select(t => t.ApsSnapshotId).Should().Equal(setter, null);
    }

    [Fact]
    public void PercentTempWithNoRate_IsUnknownDeliveryNotZero()
    {
        var (_, evidence) = NetInsulinAboveSchedule.ClipTempBasals(
            [Temp(0, 10, 2.0), Temp(10, 20, null), Temp(60, 10, 2.0)], PumpSuspensions.None, T0Mills + Hour);

        evidence.Unknown.Intervals.Should().Equal(new MillsInterval(T0Mills + 10 * Minute, T0Mills + 30 * Minute));

        // The series shows the schedule under a temp of unknown rate.
        var delivered = NetInsulinAboveSchedule.DeliveredFromSeries(
            [Point(0, 2.0, BasalDeliveryOrigin.Algorithm), Point(10, 1.0, BasalDeliveryOrigin.Inferred), Point(30, 1.0, BasalDeliveryOrigin.Inferred)],
            T0Mills + Hour, evidence);

        delivered.Should().Equal(
            new DeliveredBasalSegment(T0Mills, T0Mills + 10 * Minute, 2.0, BasalDeliveryOrigin.Algorithm),
            new DeliveredBasalSegment(T0Mills + 30 * Minute, T0Mills + Hour, 1.0, BasalDeliveryOrigin.Inferred));

        var net = new NetInsulinAboveSchedule(delivered, [new(T0Mills, T0Mills + Hour, 1.0)], []).Over(T0Mills, T0Mills + Hour);
        net.CoveredMs.Should().Be(40 * Minute);
        net.AlgorithmTemp.Should().BeApproximately(1.0 / 6, 1e-9);
    }

    [Fact]
    public void RecordedPoint_DoesNotRunOnAcrossAnUnfilledGap()
    {
        var (_, evidence) = NetInsulinAboveSchedule.ClipTempBasals([Temp(0, 10, 2.0), Temp(50, 10, 2.0)], PumpSuspensions.None, T0Mills + Hour);

        var delivered = NetInsulinAboveSchedule.DeliveredFromSeries(
            [Point(0, 2.0, BasalDeliveryOrigin.Algorithm), Point(50, 2.0, BasalDeliveryOrigin.Algorithm)],
            T0Mills + Hour, evidence);

        delivered.Sum(d => d.End - d.Start).Should().Be(20 * Minute);
    }

    [Fact]
    public void AGapPoint_IsNoDelivery_ThoughTheTimeIsInferable()
    {
        var (_, evidence) = NetInsulinAboveSchedule.ClipTempBasals([Temp(0, 10, 2.0), Temp(50, 10, 2.0)], PumpSuspensions.None, T0Mills + Hour);

        var delivered = NetInsulinAboveSchedule.DeliveredFromSeries(
            [
                Point(0, 2.0, BasalDeliveryOrigin.Algorithm), Point(10, 1.0, BasalDeliveryOrigin.Inferred),
                Point(20, null, BasalDeliveryOrigin.Unknown), Point(50, 2.0, BasalDeliveryOrigin.Algorithm),
            ],
            T0Mills + Hour, evidence);

        delivered.Should().Equal(
            new DeliveredBasalSegment(T0Mills, T0Mills + 10 * Minute, 2.0, BasalDeliveryOrigin.Algorithm),
            new DeliveredBasalSegment(T0Mills + 10 * Minute, T0Mills + 20 * Minute, 1.0, BasalDeliveryOrigin.Inferred),
            new DeliveredBasalSegment(T0Mills + 50 * Minute, T0Mills + Hour, 2.0, BasalDeliveryOrigin.Algorithm));
    }

    [Fact]
    public void Boluses_AreSplitByWhoGaveThem()
    {
        var net = new NetInsulinAboveSchedule([], [],
            [new(T0Mills, 0.3, true), new(T0Mills + Minute, 2.0, false), new(T0Mills + Hour, 5, false)])
            .Over(T0Mills, T0Mills + Hour);

        net.AutomaticBolus.Should().Be(0.3);
        net.ManualBolus.Should().Be(2.0, "the interval is half-open");
        net.NetLoopCorrection.Should().Be(0.3);
        net.Total.Should().Be(2.3);
    }

    [Fact]
    public void ManualTempSuspendAndInferred_AreTheirOwnComponents()
    {
        var net = new NetInsulinAboveSchedule(
            [
                new(T0Mills, T0Mills + 15 * Minute, 3.0, BasalDeliveryOrigin.Manual),
                new(T0Mills + 15 * Minute, T0Mills + 30 * Minute, 0, BasalDeliveryOrigin.Suspended),
                new(T0Mills + 30 * Minute, T0Mills + 45 * Minute, 1.0, BasalDeliveryOrigin.Scheduled),
                new(T0Mills + 45 * Minute, T0Mills + Hour, 1.0, BasalDeliveryOrigin.Inferred),
            ],
            [new(T0Mills, T0Mills + Hour, 1.0)], [])
            .Over(T0Mills, T0Mills + Hour);

        net.ManualTemp.Should().Be(0.5);
        net.Suspend.Should().Be(-0.25);
        net.Inferred.Should().Be(0);
        net.NetLoopCorrection.Should().Be(0);
    }

    [Fact]
    public void AnExtendedBolusTemp_IsManualBolusAboveTheScheduleOverItsDuration()
    {
        var net = new NetInsulinAboveSchedule(
            [new(T0Mills, T0Mills + Hour, 3.0, BasalDeliveryOrigin.ExtendedBolus)],
            [new(T0Mills, T0Mills + Hour, 1.0)], []);

        var half = net.Over(T0Mills + 15 * Minute, T0Mills + 45 * Minute);
        half.ManualBolus.Should().Be(1.0);
        half.ManualTemp.Should().Be(0);
        half.NetLoopCorrection.Should().Be(0);
        half.Total.Should().Be(1.0);
        half.CoveredMs.Should().Be(30 * Minute);
        net.Doses.Should().BeEmpty("it is not a dose given at once");
    }

    [Fact]
    public void AnExtendedBolusTempBelowTheSchedule_IsAShortfallOfAManualTempAndNoNegativeBolus()
    {
        var net = new NetInsulinAboveSchedule(
            [new(T0Mills, T0Mills + Hour, 0.5, BasalDeliveryOrigin.ExtendedBolus)],
            [new(T0Mills, T0Mills + Hour, 1.0)], [])
            .Over(T0Mills, T0Mills + Hour);

        net.ManualBolus.Should().Be(0);
        net.ManualTemp.Should().Be(-0.5);
    }

    [Fact]
    public void TotalInsulin_CountsAnExtendedBolusTempOnce()
    {
        var insulin = new NetInsulinAboveSchedule(
            [new(T0Mills, T0Mills + Hour, 3.0, BasalDeliveryOrigin.ExtendedBolus)],
            [new(T0Mills, T0Mills + Hour, 1.0)],
            [new(T0Mills + 10 * Minute, 0.5, false)]);
        var series = new EventSeries(new DailyProfileInputs { Zone = TimeZoneInfo.Utc, Insulin = insulin }, IntervalSet.Empty);

        series.TotalInsulin(T0Mills, T0Mills + Hour, 1).Should().Be(3.5);
    }

    [Fact]
    public void ExtendedBolusStarts_HoldEachBolusOnceAtItsFirstPieceThatGaveBolus()
    {
        static TempBasal WithId(TempBasal temp) { temp.Id = Guid.NewGuid(); return temp; }
        // The last bolus runs under the schedule.
        var (clipped, _) = NetInsulinAboveSchedule.ClipTempBasals(
            [
                WithId(Temp(0, 20, 3.0, TempBasalOrigin.ExtendedBolus)),
                WithId(Temp(20, 10, 2.0, TempBasalOrigin.ExtendedBolus)),
                WithId(Temp(30, 10, 2.0, TempBasalOrigin.Superbolus)),
                WithId(Temp(40, 10, 0.5, TempBasalOrigin.ExtendedBolus)),
            ], PumpSuspensions.None, T0Mills + Hour);
        var delivered = clipped.Select(t => new DeliveredBasalSegment(
            t.StartMills, t.EndMills!.Value, t.Rate!.Value, t.Origin.ToDeliveryOrigin()));

        // The schedule steps inside the first bolus, so that bolus runs in two pieces.
        new NetInsulinAboveSchedule(
                delivered, [new(T0Mills, T0Mills + 10 * Minute, 1.0), new(T0Mills + 10 * Minute, T0Mills + Hour, 0.8)],
                [], temps: clipped)
            .ExtendedBolusStarts.Should().Equal(T0Mills, T0Mills + 20 * Minute);
        new NetInsulinAboveSchedule(delivered, [], [], temps: clipped)
            .ExtendedBolusStarts.Should().BeEmpty("with no schedule all of it is basal");
    }

    private static IReadOnlyList<long> StartsOf(params TempBasal[] temps)
    {
        foreach (var temp in temps)
            temp.Id = Guid.NewGuid();
        var (clipped, _) = NetInsulinAboveSchedule.ClipTempBasals(temps, PumpSuspensions.None, T0Mills + 3 * Hour);
        return new NetInsulinAboveSchedule(
            clipped.Select(t => new DeliveredBasalSegment(t.StartMills, t.EndMills!.Value, t.Rate!.Value, t.Origin.ToDeliveryOrigin())),
            [new(T0Mills, T0Mills + 3 * Hour, 1.0)], [], temps: clipped, records: temps).ExtendedBolusStarts;
    }

    private static TempBasal Of(string device, TempBasal temp)
    {
        temp.Device = device;
        return temp;
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void ExtendedBolusStarts_HoldOneStartForABolusAnotherDeviceCopied(int pumpMinute, int mirrorMinute)
    {
        StartsOf(
                Temp(pumpMinute, 59, 3.0, TempBasalOrigin.ExtendedBolus),
                Of("mirror", Temp(mirrorMinute, 59, 3.0, TempBasalOrigin.ExtendedBolus)),
                Temp(90, 10, 0.5, TempBasalOrigin.Manual))
            .Should().Equal(T0Mills);
    }

    [Fact]
    public void ExtendedBolusStarts_HoldBothBolusesOfOnePump_AlsoWhenEachIsCopied()
    {
        StartsOf(
                Temp(0, 5, 3.0, TempBasalOrigin.ExtendedBolus),
                Of("mirror", Temp(1, 4, 3.0, TempBasalOrigin.ExtendedBolus)),
                Temp(5, 55, 3.0, TempBasalOrigin.ExtendedBolus),
                Of("mirror", Temp(6, 55, 3.0, TempBasalOrigin.ExtendedBolus)))
            .Should().Equal(T0Mills, T0Mills + 5 * Minute);
    }

    [Fact]
    public void ExtendedBolusStarts_HoldTheNextBolusOfADeviceWhoseCopyIsWhollyCovered()
    {
        StartsOf(
                Temp(0, 5, 3.0, TempBasalOrigin.ExtendedBolus),
                Of("mirror", Temp(0, 5, 3.0, TempBasalOrigin.ExtendedBolus)),
                Of("mirror", Temp(5, 5, 3.0, TempBasalOrigin.ExtendedBolus)),
                Temp(90, 10, 0.5, TempBasalOrigin.Manual),
                Temp(110, 10, 0.5, TempBasalOrigin.Manual))
            .Should().Equal(T0Mills, T0Mills + 5 * Minute);
    }

    [Fact]
    public void ExtendedBolusStarts_KeepASecondBolusWhoseHeadAnotherDeviceCovers()
    {
        StartsOf(
                Temp(0, 5, 3.0, TempBasalOrigin.ExtendedBolus),
                Temp(5, 55, 3.0, TempBasalOrigin.ExtendedBolus),
                Of("other", Temp(5, 5, 2.0, TempBasalOrigin.Manual)),
                Of("other", Temp(100, 5, 2.0, TempBasalOrigin.Manual)),
                Of("other", Temp(110, 5, 2.0, TempBasalOrigin.Manual)))
            .Should().Equal(T0Mills, T0Mills + 10 * Minute);
    }

    [Fact]
    public void ExtendedBolusStarts_HoldABolusOnceWhenASuspensionCutsIt()
    {
        var bolus = Temp(0, 60, 3.0, TempBasalOrigin.ExtendedBolus);
        var (first, rest) = (bolus.WithSpan(T0Mills, T0Mills + 20 * Minute), bolus.WithSpan(T0Mills + 30 * Minute, T0Mills + Hour));

        new NetInsulinAboveSchedule(
                new[] { first, rest }.Select(t => new DeliveredBasalSegment(t.StartMills, t.EndMills!.Value, 3.0, BasalDeliveryOrigin.ExtendedBolus)),
                [new(T0Mills, T0Mills + Hour, 1.0)], [], temps: [first, rest])
            .ExtendedBolusStarts.Should().Equal(T0Mills);
    }

    [Fact]
    public void ExtendedBolusStarts_HoldTheEarliestTimeOfABolus_WhenOnlyTheTailOfItsCopyIsLeft()
    {
        StartsOf(
                Temp(0, 31, 1.0),
                Temp(31, 59, 3.0, TempBasalOrigin.ExtendedBolus),
                Of("mirror", Temp(30, 62, 3.0, TempBasalOrigin.ExtendedBolus)),
                Temp(100, 10, 0.5),
                Temp(120, 10, 0.5))
            .Should().Equal(T0Mills + 31 * Minute);
    }

    [Fact]
    public void ExtendedBolusStarts_HoldBothBolusesOfTwoDevices_WhenTheyAreHoursApart()
    {
        StartsOf(
                Temp(0, 30, 3.0, TempBasalOrigin.ExtendedBolus),
                Of("other", Temp(120, 30, 3.0, TempBasalOrigin.ExtendedBolus)))
            .Should().Equal(T0Mills, T0Mills + 120 * Minute);
    }

    [Fact]
    public void ExtendedBolusStarts_LeaveOutOneThatGaveNoBolus_ThoughTheNextDid()
    {
        StartsOf(Temp(0, 30, 0.5, TempBasalOrigin.ExtendedBolus), Temp(30, 30, 3.0, TempBasalOrigin.ExtendedBolus))
            .Should().Equal(T0Mills + 30 * Minute);
    }

    [Fact]
    public void ATempThatBeganBeforeTheSchedule_IsMeasuredFromTheScheduleOn()
    {
        var net = new NetInsulinAboveSchedule(
                [new(T0Mills, T0Mills + 2 * Hour, 3.0, BasalDeliveryOrigin.Algorithm)], [new(T0Mills + Hour, T0Mills + 3 * Hour, 1.0)], [])
            .Over(T0Mills, T0Mills + 3 * Hour);

        (net.AlgorithmTemp, net.CoveredMs).Should().Be((2.0, Hour));
    }

    [Fact]
    public void DosesGivenInAnyOrder_CountAtTheirTimes_AndADoseOfNoUnitsIsNone()
    {
        var net = new NetInsulinAboveSchedule(
            [], [], [new InsulinDose(T0Mills, 0, false)],
            given: [new InsulinDose(T0Mills + 4 * Hour, 1, false), new InsulinDose(T0Mills, 2, false)]);

        net.Over(T0Mills, T0Mills + Hour).ManualBolus.Should().Be(2);
        net.Doses.Should().BeEmpty();
    }

    [Fact]
    public void AnInferredRateBelowTheBaseline_IsNegative()
    {
        var net = new NetInsulinAboveSchedule(
                [new(T0Mills, T0Mills + 30 * Minute, 0.4, BasalDeliveryOrigin.Inferred)], [new(T0Mills, T0Mills + Hour, 1.0)], [])
            .Over(T0Mills, T0Mills + Hour);

        net.Inferred.Should().BeApproximately(-0.3, 1e-9);
        net.Total.Should().BeApproximately(-0.3, 1e-9);
    }

    [Fact]
    public void OverrideScaleFactor_ScalesTheBaseline()
    {
        var baseline = new ScheduledBasal(
                [new BasalSegment(T0Mills, T0Mills + Hour, 1.0, 1.0, "Default")],
                [new ScaleFactorInterval(T0Mills + 20 * Minute, T0Mills + 40 * Minute, 0.5)])
            .Segments([]);

        baseline.Should().Equal(
            new RateSegment(T0Mills, T0Mills + 20 * Minute, 1.0),
            new RateSegment(T0Mills + 20 * Minute, T0Mills + 40 * Minute, 0.5),
            new RateSegment(T0Mills + 40 * Minute, T0Mills + Hour, 1.0));

        var net = new NetInsulinAboveSchedule(
            [new(T0Mills, T0Mills + Hour, 0.5, BasalDeliveryOrigin.Algorithm)], baseline, [])
            .Over(T0Mills, T0Mills + Hour);
        net.AlgorithmTemp.Should().BeApproximately(-1.0 / 3, 1e-9, "the override's 0.5 U/h is not the loop's doing");
    }

    [Fact]
    public void ScheduleFill_HoldsOnlyBetweenNearbyPumpEvidence()
    {
        // Temps for the first two hours, a 2-hour gap, an hour of temps, then an 8-hour outage
        // and one more temp. The series fills every gap from the schedule.
        var (_, evidence) = NetInsulinAboveSchedule.ClipTempBasals(
            [Temp(0, 120, 2.0), Temp(240, 60, 2.0), Temp(780, 30, 2.0)], PumpSuspensions.None, T0Mills + Hour);

        var delivered = NetInsulinAboveSchedule.DeliveredFromSeries(
            [
                Point(-300, 1.0, BasalDeliveryOrigin.Inferred),
                Point(0, 2.0, BasalDeliveryOrigin.Algorithm),
                Point(120, 1.0, BasalDeliveryOrigin.Inferred),
                Point(240, 2.0, BasalDeliveryOrigin.Algorithm),
                Point(300, 1.0, BasalDeliveryOrigin.Inferred),
                Point(780, 2.0, BasalDeliveryOrigin.Algorithm),
                Point(810, 1.0, BasalDeliveryOrigin.Inferred),
            ],
            T0Mills + 1200 * Minute, evidence);

        delivered.Where(d => d.Origin == BasalDeliveryOrigin.Inferred)
            .Select(d => (d.Start, d.End))
            .Should().Equal([(T0Mills + 120 * Minute, T0Mills + 240 * Minute)],
                "a 2-hour gap between temps ran the schedule; before the first temp, the 8-hour outage and after the last there is no evidence");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void ScheduleFill_NeedsEvidenceNoMoreThanTheBoundApart(long extraMs, bool filled)
    {
        var resume = T0Mills + 10 * Minute + NetInsulinAboveSchedule.MaxInferredGapMs + extraMs;
        var (_, evidence) = NetInsulinAboveSchedule.ClipTempBasals(
            [Temp(0, 10, 2.0), TempAt(resume, 10, 2.0)], PumpSuspensions.None, T0Mills + Hour);

        evidence.Inferable.Contains(T0Mills + 60 * Minute).Should().Be(filled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScheduleFill_AtTheRangeEnd_IsClosedByEvidenceAfterIt(bool evidenceAfterTheEnd)
    {
        var to = T0Mills + 2 * Hour;
        List<TempBasal> temps = [Temp(0, 60, 2.0)];
        if (evidenceAfterTheEnd)
            temps.Add(TempAt(T0Mills + 4 * Hour, 30, 2.0));
        var (_, evidence) = NetInsulinAboveSchedule.ClipTempBasals(temps, PumpSuspensions.None, T0Mills + Hour);

        var delivered = NetInsulinAboveSchedule.DeliveredFromSeries(
            [Point(0, 2.0, BasalDeliveryOrigin.Algorithm), Point(60, 1.0, BasalDeliveryOrigin.Inferred)], to, evidence);

        delivered.Where(d => d.Origin == BasalDeliveryOrigin.Inferred).Sum(d => d.End - d.Start)
            .Should().Be(evidenceAfterTheEnd ? Hour : 0);
    }

    private static TempBasal TempAt(long startMills, int durationMinutes, double rate) => new()
    {
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(startMills).UtcDateTime,
        EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(startMills + durationMinutes * Minute).UtcDateTime,
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
        Device = "pump",
    };

    [Fact]
    public void OverlappingOverrides_TheLatestStartedIsInForce()
    {
        var baseline = new ScheduledBasal(
                [new BasalSegment(T0Mills, T0Mills + Hour, 1.0, 1.0, "Default")],
                [
                    new ScaleFactorInterval(T0Mills, T0Mills + 40 * Minute, 0.5),
                    new ScaleFactorInterval(T0Mills + 10 * Minute, T0Mills + 20 * Minute, 2.0),
                ])
            .Segments([]);

        baseline.Should().Equal(
            new RateSegment(T0Mills, T0Mills + 10 * Minute, 0.5),
            new RateSegment(T0Mills + 10 * Minute, T0Mills + 20 * Minute, 2.0),
            new RateSegment(T0Mills + 20 * Minute, T0Mills + 40 * Minute, 0.5),
            new RateSegment(T0Mills + 40 * Minute, T0Mills + Hour, 1.0));
    }

    private static BasalPoint Point(int minute, double? rate, BasalDeliveryOrigin origin) =>
        new() { Timestamp = T0Mills + minute * Minute, Rate = rate, Origin = origin };
}
