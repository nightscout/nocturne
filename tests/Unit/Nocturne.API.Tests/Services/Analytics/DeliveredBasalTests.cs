using Nocturne.Infrastructure.Data.Services;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class DeliveredBasalTests
{
    private static readonly DateTime Start = new(2026, 7, 4, 0, 0, 0, DateTimeKind.Utc);
    private const long Hour = 60 * 60 * 1000;
    private static readonly long T0 = Start.ToMills();

    private static BasalSegment Schedule(double fromHours, double toHours, double rate) =>
        new(T0 + (long)(fromHours * Hour), T0 + (long)(toHours * Hour), rate, rate, "Default");

    private static TempBasal Temp(double fromHours, double toHours, double? rate, string? device = null, string? source = null) => new()
    {
        StartTimestamp = Start.AddHours(fromHours),
        EndTimestamp = Start.AddHours(toHours),
        Rate = rate,
        ScheduledRate = 1.0,
        Origin = TempBasalOrigin.Algorithm,
        Device = device,
        DataSource = source,
    };

    private static BasalInjection Dose(double atHours, double units = 20, string? source = null) =>
        new() { Timestamp = Start.AddHours(atHours), Units = units, DataSource = source };

    private static StateSpan Suspension(double fromHours, double? toHours) =>
        MockStateSpans.Suspension(T0 + (long)(fromHours * Hour), toHours is { } h ? T0 + (long)(h * Hour) : null);

    private static BasalRecords Records(
        double endHours = 24,
        TempBasal[]? temps = null,
        double[]? algorithmBoluses = null,
        PumpSuspensions? suspensions = null,
        BasalInjection[]? doses = null) =>
        new(Start, Start.AddHours(endHours), temps ?? [], (algorithmBoluses ?? []).Select(Start.AddHours),
            suspensions ?? PumpSuspensions.None, doses ?? []);

    private static BasalScheduleAccess Known(params BasalSegment[] schedule) =>
        BasalScheduleAccess.From(_ => Task.FromResult<ProfileBasalSchedule?>(new ProfileBasalSchedule(schedule, [])));

    private static BasalScheduleAccess Flat() => Known(Schedule(-100, 200, 1.0));

    private static InsulinDeliveryReader ReaderAt(double nowHours) =>
        InsulinDeliveryReaders.Over(time: new FakeTimeProvider(new DateTimeOffset(Start.AddHours(nowHours))));

    private static Task<DeliveredBasal> DeliverAsync(BasalRecords records, BasalScheduleAccess schedule, double nowHours = 1000) =>
        ReaderAt(nowHours).DeliverAsync(records, records.From, records.To, schedule, CancellationToken.None);

    private static List<(double From, double To, double? Rate)> Hours(IEnumerable<TempBasal> pieces) =>
        [.. pieces.Select(p => ((p.StartMills - T0) / (double)Hour, (p.EndMills!.Value - T0) / (double)Hour, p.Rate))];

    [Fact]
    public async Task TheSchedule_FillsOnlyTheTimeNoTempOrSuspensionCovers()
    {
        var basal = await DeliverAsync(
            Records(6, [Temp(0, 2, 3.0)], suspensions: PumpSuspensions.Of([Suspension(4, 5)])), Flat());

        Hours(basal.Fill).Should().Equal((2, 4, 1.0), (5, 6, 1.0));
        basal.UncountedTime.Should().Be(TimeSpan.Zero);
        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task ASchedule_ReadOverMoreThanTheWindow_IsCutToIt()
    {
        var basal = await DeliverAsync(Records(6), Known(Schedule(-2, 3, 1.0), Schedule(3, 9, 2.0)));

        Hours(basal.Fill).Should().Equal((0, 3, 1.0), (3, 6, 2.0));
    }

    [Fact]
    public async Task TimeLeftToAScheduleThatIsNotKnown_IsUncounted()
    {
        var basal = await DeliverAsync(Records(6, [Temp(0, 1, 3.0)]), Known(Schedule(0, 3, 1.0)));

        Hours(basal.Fill).Should().Equal((1, 3, 1.0));
        basal.UncountedTime.Should().Be(TimeSpan.FromHours(3));
        basal.IsEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task ScheduleMissingHours_CountTheTimeNeitherAScheduleNorARateCovers()
    {
        var basal = await DeliverAsync(
            Records(10, [Temp(0, 1, 3.0), Temp(4, 5, null), Temp(6, 7, 0.5)]), Known(Schedule(0, 3, 1.0), Schedule(8, 9.5, 1.0)));

        basal.ScheduleMissingHours.Should().Be(4.5, "3 to 6 with the temp of unknown rate, 7 to 8, and 9.5 to 10");
        basal.ScheduleMissingHoursWithin(T0 + 5 * Hour, T0 + 8 * Hour).Should().Be(2);
        basal.ScheduleMissingHoursWithin(T0, T0 + 3 * Hour).Should().Be(0);
        basal.Pieces.Sum(p => StatisticsService.GetTempBasalInsulin(p) ?? 0).Should()
            .BeApproximately(3.0 + 2.0 + 0.5 + 1.5, 1e-9, "the total covers only what is known");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(3, true)]
    [InlineData(-71, true)]
    [InlineData(-73, false)]
    public async Task APumpStatus_ShowsAPumpToTheChart_AndAddsNoHoursToATotal(int? atHours, bool shown)
    {
        var statuses = new Mock<IPumpSnapshotRepository>();
        statuses
            .Setup(r => r.GetLatestFromPumpAsync(Start.AddHours(6), It.IsAny<CancellationToken>()))
            .ReturnsAsync(atHours is { } at ? new PumpSnapshot { Timestamp = Start.AddHours(at) } : null);
        var reader = InsulinDeliveryReaders.Over(
            time: new FakeTimeProvider(new DateTimeOffset(Start.AddHours(1000))), pumpSnapshots: statuses.Object);

        (await reader.ShowsAPumpAsync(Start, Start.AddHours(6), CancellationToken.None)).Should().Be(shown);
        statuses.Invocations.Clear();

        var basal = await reader.DeliverAsync(Records(6), Start, Start.AddHours(6), Known(), CancellationToken.None);

        basal.ScheduleMissingHours.Should().Be(0);
        statuses.Invocations.Should().BeEmpty("the figures are served without the devices scope");
    }

    [Theory]
    [InlineData(-100, 200, true)]
    [InlineData(-71, -70, true)]
    [InlineData(-75, -73, false)]
    [InlineData(-100, null, false)]
    public void ASuspension_IsAPumpRecordWhenItRanInTheWindowOrShortlyBeforeIt(int from, int? to, bool shown) =>
        Records(6, suspensions: PumpSuspensions.Of([Suspension(from, to)])).HoldsAPumpRecord.Should().Be(shown);

    [Fact]
    public async Task ATempWhoseRateIsNotKnown_WithNoSchedule_IsMissingScheduleThoughNoGapIsLeft()
    {
        var basal = await DeliverAsync(Records(6, [Temp(-1, 6, null)]), Known());

        basal.ScheduleMissingHours.Should().Be(6);
    }

    [Fact]
    public async Task ATempWhoseRateIsNotKnown_UnderASchedule_IsNotMissingASchedule()
    {
        var basal = await DeliverAsync(Records(6, [Temp(0, 2, null)]), Flat());

        basal.ScheduleMissingHours.Should().Be(0);
    }

    [Fact]
    public async Task WithNoPumpRecordAndNoSchedule_NoScheduleIsCalledMissing()
    {
        var basal = await DeliverAsync(Records(24), Known());

        basal.UncountedTime.Should().Be(TimeSpan.FromHours(24));
        basal.ScheduleMissingHours.Should().Be(0);
    }

    [Fact]
    public async Task WithAScheduleForPartOfTheTimeAndNoPumpRecord_TheRestIsMissingIt()
    {
        var basal = await DeliverAsync(Records(24), Known(Schedule(0, 20, 1.0)));

        basal.ScheduleMissingHours.Should().Be(4);
    }

    [Theory]
    [InlineData(-80 * 24, 0)]
    [InlineData(-73, 0)]
    [InlineData(-50, 24)]
    public async Task ASuspension_IsAPumpRecordOnlyInTheTimeADayOnItsOwnReads(double hours, double missing)
    {
        var suspended = Suspension(hours, hours + 0.5);
        var ninetyDays = new BasalRecords(Start.AddDays(-89), Start.AddDays(1), [], [], PumpSuspensions.Of([suspended]), []);
        var dayRead = hours >= -72 ? PumpSuspensions.Of([suspended]) : PumpSuspensions.None;

        var ofLongerRead = await DeliverAsync(ninetyDays.Within(Start, Start.AddDays(1)), Known());
        var ofItsOwnRead = await DeliverAsync(Records(suspensions: dayRead), Known());

        ofLongerRead.ScheduleMissingHours.Should().Be(missing);
        ofItsOwnRead.ScheduleMissingHours.Should().Be(missing);
    }

    [Fact]
    public async Task ASuspensionAfterTheWindow_IsNotAPumpRecordOfIt()
    {
        var records = new BasalRecords(Start, Start.AddDays(7), [], [], PumpSuspensions.Of([Suspension(100, 101)]), []);

        var day = await DeliverAsync(records.Within(Start, Start.AddDays(1)), Known());

        day.ScheduleMissingHours.Should().Be(0);
    }

    [Fact]
    public async Task WithOnlyASuspensionAndNoSchedule_TheRestIsMissingIt()
    {
        var basal = await DeliverAsync(Records(6, suspensions: PumpSuspensions.Of([Suspension(4, 5)])), Known());

        basal.ScheduleMissingHours.Should().Be(5);
    }

    [Fact]
    public async Task WithOnlyAnAlgorithmBolusAndNoSchedule_TheTimeAfterItIsMissingIt()
    {
        var basal = await DeliverAsync(Records(6, algorithmBoluses: [2]), Known());

        basal.ScheduleMissingHours.Should().Be(4);
    }

    [Fact]
    public async Task ASuspensionLongBeforeADayInsideALongerRead_DoesNotShowAPumpBeforeTheFirstDose()
    {
        var records = new BasalRecords(
            Start.AddDays(-30), Start.AddDays(1), [], [], PumpSuspensions.Of([Suspension(-240, -239)]), [Dose(6)]);

        var day = await ReaderAt(24).DeliverAsync(records, Start, Start.AddDays(1), Flat(), CancellationToken.None);

        day.Fill.Should().BeEmpty();
        day.UncountedTime.Should().Be(TimeSpan.FromHours(6));
    }

    [Fact]
    public async Task AScheduleThatMayNotBeRead_IsNotCalledMissing()
    {
        var basal = await DeliverAsync(Records(6, [Temp(0, 1, 3.0)]), BasalScheduleAccess.NotReadable);

        basal.UncountedTime.Should().Be(TimeSpan.FromHours(5));
        basal.ScheduleMissingHours.Should().Be(0);
    }

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 0)]
    public async Task OnAPublicShare_NoScheduleIsReadAndNoneIsCalledMissing(bool share, double missing)
    {
        var context = new CategoryReadContext();
        if (share)
            context.MarkShare();
        var segments = MockBasalSegments.None();
        var reader = InsulinDeliveryReaders.Over(
            time: new FakeTimeProvider(new DateTimeOffset(Start.AddHours(100))), basalSegments: segments.Object, readContext: context);
        var records = Records(6, [Temp(0, 1, 3.0)]);

        var basal = await reader.DeliverAsync(
            records, records.From, records.To, reader.ScheduleOver(records.From, records.To), CancellationToken.None);

        basal.ScheduleMissingHours.Should().Be(missing);
        basal.IsEstimated.Should().BeTrue();
        segments.Invocations.Should().HaveCount(share ? 0 : 1);
    }

    [Fact]
    public async Task TimeWithNoScheduleUnderATemp_IsCounted()
    {
        var basal = await DeliverAsync(Records(6, [Temp(-1, 0, 1.0), Temp(3, 6, 0.5)]), Known(Schedule(0, 3, 1.0)));

        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task ATempWhoseRateIsNotKnown_IsUncountedTime()
    {
        var basal = await DeliverAsync(Records(6, [Temp(0, 2, null)]), Flat());

        basal.UncountedTime.Should().Be(TimeSpan.FromHours(2));
        basal.IsEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task TimeAfterNow_IsNeitherDeliveredNorUncounted()
    {
        var basal = await DeliverAsync(Records(6), Known(Schedule(0, 3, 1.0)), nowHours: 3);

        Hours(basal.Pieces).Should().Equal((0, 3, 1.0));
        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task OnALoop_TheTimeBeforeItsFirstTemp_IsUncounted()
    {
        var basal = await DeliverAsync(Records(6, [Temp(3, 4, 2.0)]), Flat());

        Hours(basal.Fill).Should().Equal((4, 6, 1.0));
        basal.UncountedTime.Should().Be(TimeSpan.FromHours(3));
    }

    [Fact]
    public async Task OnALoop_TheTimeBeforeItsFirstAlgorithmBolus_IsUncounted()
    {
        var basal = await DeliverAsync(Records(6, algorithmBoluses: [2, 4]), Flat());

        Hours(basal.Fill).Should().Equal((2, 6, 1.0));
        basal.UncountedTime.Should().Be(TimeSpan.FromHours(2));
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-60)]
    public async Task OnALoop_ARecordBeforeTheWindow_FillsTheWindowFromItsStart(double firstTempAt)
    {
        var basal = await DeliverAsync(Records(6, [Temp(firstTempAt, firstTempAt + 1, 2.0), Temp(2, 3, 0.5)]), Flat());

        Hours(basal.Fill).Should().Equal((0, 2, 1.0), (3, 6, 1.0));
        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task AnUploadGapAfterTheLoopsFirstRecord_IsFilled()
    {
        var basal = await DeliverAsync(Records(24, [Temp(1, 2, 2.0), Temp(20, 21, 0.5)]), Flat());

        Hours(basal.Fill).Should().Equal((2, 20, 1.0), (21, 24, 1.0));
    }

    /// <summary>
    /// A device-less stream of two records overlaps a stream of three, which steps the rate more finely and
    /// wins. The three fill pieces would outrank it if they joined the device-less stream.
    /// </summary>
    [Fact]
    public async Task TheFill_IsAStreamOfItsOwn_SoTheRealStreamsRankAsWithoutIt()
    {
        TempBasal[] temps =
        [
            Temp(1, 3, 2.0),
            Temp(5, 6, 2.0),
            Temp(2, 2.5, 0.5, "pump-b"),
            Temp(2.5, 2.8, 0.5, "pump-b"),
            Temp(2.8, 3, 0.5, "pump-b"),
        ];
        var basal = await DeliverAsync(Records(24, temps), Known(Schedule(0, 12, 1.0), Schedule(12, 24, 0.8)));
        var until = T0 + 24 * Hour;

        var withFill = StatisticsService.DeliveredWithin(basal.TempBasals, PumpSuspensions.None, Start, until)
            .Where(p => p.Origin != TempBasalOrigin.Scheduled);

        Hours(withFill).Should().Equal(Hours(StatisticsService.DeliveredWithin(temps, PumpSuspensions.None, Start, until)));
        basal.Fill.Should().HaveCount(3);
    }

    [Fact]
    public async Task WithNoDoseRead_TheScheduleIsTheBasal()
    {
        var basal = await DeliverAsync(Records(), Flat());

        Hours(basal.Fill).Should().Equal((0, 24, 1.0));
        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task ADoseOfNoUnits_IsNoDose()
    {
        var basal = await DeliverAsync(Records(doses: [Dose(1, units: 0)]), Flat());

        Hours(basal.Fill).Should().Equal((0, 24, 1.0));
    }

    [Fact]
    public async Task AfterADoseThenAPumpRecord_TheScheduleFills()
    {
        var basal = await DeliverAsync(Records(temps: [Temp(-5, -4, 2.0)], doses: [Dose(-30)]), Flat());

        Hours(basal.Fill).Should().Equal((0, 24, 1.0));
        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task ADoseInTheLastThreeDays_IsTheBasal()
    {
        var basal = await DeliverAsync(Records(doses: [Dose(-2), Dose(22)]), Flat());

        basal.Fill.Should().BeEmpty();
        basal.InjectionsGiven.Should().ContainSingle();
        basal.ScheduleRead.Should().BeFalse("no time is left to it");
        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task AWindowOnInjectionsWithNoDoseInIt_IsNotExact()
    {
        var basal = await DeliverAsync(Records(doses: [Dose(-12)]), Flat());

        basal.Fill.Should().BeEmpty();
        basal.UncountedTime.Should().Be(TimeSpan.Zero);
        basal.IsEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task ADoseMoreThanThreeDaysOld_LeavesTheTimeAfterItUncounted()
    {
        var basal = await DeliverAsync(Records(doses: [Dose(-60)]), Flat());

        basal.Fill.Should().BeEmpty();
        basal.UncountedTime.Should().Be(TimeSpan.FromHours(12));
        basal.IsEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task ADayReadAloneWhoseLastDoseIsOutOfReach_FillsAsAPumpWould()
    {
        var basal = await DeliverAsync(Records(doses: [Dose(-73)]), Flat());

        Hours(basal.Fill).Should().Equal((0, 24, 1.0));
        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task TheTimeBeforeTheFirstRecord_WhenThatIsADose_IsUncounted()
    {
        var basal = await DeliverAsync(Records(doses: [Dose(6)]), Flat());

        basal.Fill.Should().BeEmpty();
        basal.UncountedTime.Should().Be(TimeSpan.FromHours(6));
        basal.IsEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task AWindowWhoseNextRecordIsADoseAfterIt_IsUncounted_ReadAloneOrInsideALongerRead()
    {
        var alone = await DeliverAsync(Records(doses: [Dose(32)]), Flat());
        var inside = await ReaderAt(1000).DeliverAsync(
            Records(48, doses: [Dose(32)]), Start, Start.AddHours(24), Flat(), CancellationToken.None);

        foreach (var basal in new[] { alone, inside })
        {
            basal.Fill.Should().BeEmpty();
            basal.InjectionsGiven.Should().BeEmpty();
            basal.UncountedTime.Should().Be(TimeSpan.FromHours(24));
            basal.IsEstimated.Should().BeTrue();
        }
    }

    [Fact]
    public async Task AFirstDose_LeavesOnlyTheThreeDaysBeforeItUnknown_InALongReadAsInAShortOne()
    {
        var records = Records(240, doses: [Dose(200)]);
        var reader = ReaderAt(1000);

        var whole = await reader.DeliverAsync(records, Start, Start.AddHours(240), Flat(), CancellationToken.None);
        var firstDay = await reader.DeliverAsync(records, Start, Start.AddHours(24), Flat(), CancellationToken.None);

        Hours(whole.Fill).Should().Equal((0, 128, 1.0));
        whole.UncountedTime.Should().Be(TimeSpan.FromHours(72));
        whole.IsEstimated.Should().BeTrue();
        Hours(firstDay.Fill).Should().Equal((0, 24, 1.0));
        firstDay.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task ADayInsideALongerRead_IsJudgedByTheRecordsUpToItsEnd()
    {
        var records = Records(72, suspensions: PumpSuspensions.Of([Suspension(50, 51)]), doses: [Dose(30)]);

        var firstDay = await ReaderAt(1000).DeliverAsync(records, Start, Start.AddHours(24), Flat(), CancellationToken.None);

        firstDay.Fill.Should().BeEmpty();
        firstDay.UncountedTime.Should().Be(TimeSpan.FromHours(24));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALoopRecordLongBeforeADayInsideALongerRead_DoesNotMakeItsScheduleCertain(bool temp)
    {
        double[] loop = [24, 80 * 24 + 3];
        var records = temp
            ? Records(90 * 24, [.. loop.Select(at => Temp(at, at + 0.5, 1.0))])
            : Records(90 * 24, algorithmBoluses: loop);

        var day = await ReaderAt(5000).DeliverAsync(
            records, Start.AddDays(80), Start.AddDays(81), Known(Schedule(0, 90 * 24, 1.0)), CancellationToken.None);

        day.UncountedTime.Should().Be(TimeSpan.FromHours(3));
        day.IsEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task ADayWithNoRecord_IsAPumpsUpToThreeDaysBeforeTheFirstDoseAfterIt()
    {
        var basal = await DeliverAsync(Records(doses: [Dose(84), Dose(94)]), Flat());

        Hours(basal.Fill).Should().Equal((0, 12, 1.0));
        basal.UncountedTime.Should().Be(TimeSpan.FromHours(12));
    }

    [Fact]
    public async Task ADoseAtTheStartOfTheDay_MakesItsBasalExact_AndOneAtItsEndDoesNot()
    {
        var atStart = await DeliverAsync(Records(doses: [Dose(0)]), Flat());
        var atEnd = await DeliverAsync(Records(doses: [Dose(-12), Dose(24)]), Flat());

        atStart.InjectionsGiven.Should().ContainSingle();
        atStart.IsEstimated.Should().BeFalse();
        atEnd.IsEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task ADoseAfterTheWindow_ChangesNothingWhenAPumpRecordCameBeforeIt()
    {
        var basal = await DeliverAsync(
            Records(suspensions: PumpSuspensions.Of([Suspension(-5, -4)]), doses: [Dose(32)]), Flat());

        Hours(basal.Fill).Should().Equal((0, 24, 1.0));
        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task OnInjectionsWithAPumpLeftSuspended_ADayWithADose_IsExact()
    {
        var basal = await DeliverAsync(
            Records(suspensions: PumpSuspensions.Of([Suspension(-48, 200)]), doses: [Dose(-26), Dose(-2), Dose(22)]), Flat());

        basal.Fill.Should().BeEmpty();
        basal.UncountedTime.Should().Be(TimeSpan.Zero);
        basal.IsEstimated.Should().BeFalse("a suspended pump delivers no basal beside the doses");
    }

    [Fact]
    public async Task TheTimeBeforeTheFirstRecord_WhenThatIsAPumps_IsFilled()
    {
        var basal = await DeliverAsync(
            Records(suspensions: PumpSuspensions.Of([Suspension(10, 11)]), doses: [Dose(20)]), Flat());

        Hours(basal.Fill).Should().Equal((0, 10, 1.0), (11, 20, 1.0));
        basal.UncountedTime.Should().Be(TimeSpan.Zero);
        basal.IsEstimated.Should().BeTrue("the window holds both a pump and injections");
    }

    [Fact]
    public async Task TheEndOfASuspension_IsAPumpRecordOnlyWhenThePumpReportedIt()
    {
        var reported = await DeliverAsync(
            Records(suspensions: PumpSuspensions.Of([Suspension(1, 6)]), doses: [Dose(3)]), Flat());
        var inferred = await DeliverAsync(
            Records(
                suspensions: PumpSuspensions.Of([Suspension(1, null)]).ResumedBy([], [new Bolus { Timestamp = Start.AddHours(6), Insulin = 1 }], []),
                doses: [Dose(3)]),
            Flat());

        Hours(reported.Fill).Should().Equal((0, 1, 1.0), (6, 24, 1.0));
        Hours(inferred.Fill).Should().Equal((0, 1, 1.0));
    }

    [Fact]
    public async Task TheEndOfATemp_IsNotAPumpRecord()
    {
        var basal = await DeliverAsync(Records(temps: [Temp(0, 4, 2.0)], doses: [Dose(2)]), Flat());

        basal.Fill.Should().BeEmpty("the dose is the latest record");
        basal.IsEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task AMoveFromInjectionsToAPump_LeavesOnlyThePartWithBothInexact()
    {
        var basal = await DeliverAsync(Records(48, algorithmBoluses: [5], doses: [Dose(-2)]), Flat());

        Hours(basal.Fill).Should().Equal((5, 48, 1.0));
        basal.IsEstimated.Should().BeTrue();
        basal.IsEstimatedWithin(T0, T0 + 24 * Hour).Should().BeTrue();
        basal.IsEstimatedWithin(T0 + 24 * Hour, T0 + 48 * Hour).Should().BeFalse();
    }

    [Fact]
    public async Task WhenTheScheduleMayNotBeRead_ThePumpsUnreportedTimeIsUncounted()
    {
        var basal = await DeliverAsync(Records(temps: [Temp(0, 2, 2.0)]), BasalScheduleAccess.NotReadable);

        basal.Fill.Should().BeEmpty();
        basal.UncountedTime.Should().Be(TimeSpan.FromHours(22));
        basal.ScheduleRead.Should().BeFalse();
    }

    [Fact]
    public async Task TheSchedule_IsReadOnceForEveryDeliveryThatSharesIt()
    {
        var reads = 0;
        var schedule = BasalScheduleAccess.From(_ =>
        {
            reads++;
            return Task.FromResult<ProfileBasalSchedule?>(new ProfileBasalSchedule([Schedule(0, 48, 1.0)], []));
        });
        var reader = ReaderAt(1000);
        var records = Records(48);

        var whole = await reader.DeliverAsync(records, Start, Start.AddHours(48), schedule, CancellationToken.None);
        var secondDay = await reader.DeliverAsync(records, Start.AddHours(24), Start.AddHours(48), schedule, CancellationToken.None);

        reads.Should().Be(1);
        whole.ScheduleRead.Should().BeTrue();
        Hours(secondDay.Fill).Should().Equal((24, 48, 1.0));
    }

    [Fact]
    public async Task Calculate_AddsTheFillToTheTotalWithoutCountingItAsARecord()
    {
        var reader = ReaderAt(1000);
        var records = new InsulinDeliveryRecords(new InsulinRecords([], [], Records(temps: [Temp(0, 2, 2.0)])), []);
        var basal = await reader.DeliverAsync(records.Insulin.Basal, Start, Start.AddDays(1), Flat(), CancellationToken.None);

        var statistics = reader.Calculate(records, basal, Start, Start.AddDays(1));

        statistics.TotalBasal.Should().Be(26, "the temp's 4 U and 22 hours of schedule at 1 U/h");
        statistics.BasalCount.Should().Be(1, "the fill is not a delivery record");
        statistics.IsBasalEstimated.Should().BeFalse();
        records.Insulin.TempBasals.Should().ContainSingle();
    }

    [Fact]
    public async Task Calculate_WithoutTheSchedule_CountsTheRecordedBasalAndSaysItIsNotExact()
    {
        var reader = ReaderAt(1000);
        var records = new InsulinDeliveryRecords(new InsulinRecords([], [], Records(temps: [Temp(0, 2, 2.0)])), []);
        var basal = await reader.DeliverAsync(
            records.Insulin.Basal, Start, Start.AddDays(1), BasalScheduleAccess.NotReadable, CancellationToken.None);

        var statistics = reader.Calculate(records, basal, Start, Start.AddDays(1));

        (statistics.TotalBasal, statistics.IsBasalEstimated).Should().Be((4.0, true));
    }

    [Fact]
    public async Task AWithheldSchedule_IsToldAsTheTimeLeftToIt_AndHidesTheSplit()
    {
        var reader = ReaderAt(1000);
        var records = new InsulinDeliveryRecords(
            new InsulinRecords([new Bolus { Timestamp = Start.AddHours(3), Insulin = 4 }], [], Records(temps: [Temp(0, 2, 2.0), Temp(20, 24, 1.0)])), []);
        var basal = await reader.DeliverAsync(
            records.Insulin.Basal, Start, Start.AddDays(1), BasalScheduleAccess.Withheld, CancellationToken.None);

        basal.ScheduleWithheldHours.Should().Be(18);
        basal.ScheduleWithheldHoursWithin(T0, T0 + 4 * Hour).Should().Be(2);
        basal.ScheduleMissingHours.Should().Be(0, "a schedule that is not shared is not a missing one");

        var statistics = reader.Calculate(records, basal, Start, Start.AddDays(1));
        statistics.Tdd.Should().Be(12);
        statistics.BasalScheduleWithheldHours.Should().Be(18);
        statistics.BasalPercent.Should().BeNull();
        statistics.BolusPercent.Should().BeNull();
    }

    [Fact]
    public async Task AWithheldSchedule_MarksNoOtherGap()
    {
        var recorded = await DeliverAsync(Records(temps: [Temp(0, 24, 1.0)]), BasalScheduleAccess.Withheld);
        var onInjections = await DeliverAsync(Records(doses: [Dose(0)]), BasalScheduleAccess.Withheld);
        var member = await DeliverAsync(Records(temps: [Temp(0, 2, 2.0)]), BasalScheduleAccess.NotReadable);
        var owner = await DeliverAsync(Records(temps: [Temp(0, 2, 2.0)]), Known());

        new[] { recorded, onInjections, member, owner }.Should().OnlyContain(b => b.ScheduleWithheldHours == 0);
        owner.ScheduleMissingHours.Should().Be(22);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task ATotal_CountsTheScheduleBesideAnyRecordOfTheWindow(bool manual, bool algorithm, bool carbs)
    {
        var bolus = new Bolus { Timestamp = Start.AddHours(1), Insulin = 1 };
        var records = new InsulinDeliveryRecords(
            new InsulinRecords(manual ? [bolus] : [], algorithm ? [bolus] : [], Records()),
            carbs ? [new CarbIntake { Timestamp = Start.AddHours(1), Carbs = 20 }] : []);
        var (basal, recorded) = await ReaderAt(1000).DeliverTotalAsync(
            records, Start, Start.AddDays(1), Flat(), CancellationToken.None);

        recorded.Should().BeTrue();
        Hours(basal.Fill).Should().Equal((0, 24, 1.0));
    }

    [Fact]
    public async Task ATotal_OfAWindowWithNothingRecorded_HasNoBasal()
    {
        var (basal, recorded) = await ReaderAt(1000).DeliverTotalAsync(
            new InsulinDeliveryRecords(new InsulinRecords([], [], Records(48, temps: [Temp(30, 31, 1.0)])), []), Start, Start.AddDays(1), Flat(), CancellationToken.None);

        recorded.Should().BeFalse("the temp basal is after the window");
        basal.Pieces.Should().BeEmpty();
        basal.ScheduleMissingHours.Should().Be(0);
    }

    [Fact]
    public async Task ARead_ReachesThreeDaysBeforeTheWindow_AndADeliveryWithinItOneDay()
    {
        var temps = new Mock<ITempBasalRepository>();
        PumpDeliveryStores.HoldTempBasals(temps, Temp(-73, -72.5, 1.0), Temp(-60, -59, 1.0), Temp(-3, 1, 2.0));
        var reader = InsulinDeliveryReaders.Over(temps.Object);

        var records = await reader.ReadBasalAsync(Start, Start.AddDays(1), CancellationToken.None);

        Hours(records.TempBasals).Should().Equal((-3, 1, 2.0));
        temps.Verify(r => r.GetAsync(
            Start.AddHours(-72), Start.AddDays(1), null, null, int.MaxValue, 0, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>A dose 70 hours before the day and a temp basal ten hours later: the person moved to a pump.</summary>
    [Fact]
    public async Task ADayInsideALongerRead_KnowsAPumpByATempLongBeforeIt()
    {
        var records = new BasalRecords(
            Start.AddDays(-1), Start.AddDays(1), [Temp(-60, -50, 1.0)], [], PumpSuspensions.None, [Dose(-70)]);

        var day = await ReaderAt(24).DeliverAsync(records, Start, Start.AddDays(1), Flat(), CancellationToken.None);

        Hours(day.Fill).Should().Equal((0, 24, 1.0));
        day.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task ASuspensionBeforeALoopsFirstRecord_DoesNotShowThatTheLoopRan()
    {
        var basal = await DeliverAsync(
            Records(temps: [Temp(10, 24, 2.0)], suspensions: PumpSuspensions.Of([Suspension(2, 3)])), Flat());

        basal.Fill.Should().BeEmpty();
        basal.UncountedTime.Should().Be(TimeSpan.FromHours(9));
    }

    [Fact]
    public async Task ASuspensionSinceTheLastDose_ShowsAPump_ThoughItIsReadFromDaysBefore()
    {
        var injections = new Mock<IBasalInjectionRepository>();
        PumpDeliveryStores.HoldBasalInjections(injections, Dose(-60));
        var spans = new Mock<Core.Contracts.Repositories.IStateSpanRepository>();
        PumpDeliveryStores.HoldPumpModeLikeTheRepository(spans, Suspension(-30, -29));
        var reader = InsulinDeliveryReaders.Over(basalInjections: injections.Object, stateSpans: spans.Object);

        var records = await reader.ReadBasalAsync(Start, Start.AddDays(1), CancellationToken.None);
        var basal = await DeliverAsync(records, Flat());

        Hours(basal.Fill).Should().Equal((0, 24, 1.0));
        basal.IsEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task ALoopOfAnotherSource_DoesNotMakeTheDosesOfOneSourceInexact()
    {
        var injections = new Mock<IBasalInjectionRepository>();
        PumpDeliveryStores.HoldBasalInjections(injections, Dose(-16, source: "a"), Dose(8, source: "a"));
        var boluses = new Mock<IBolusRepository>();
        PumpDeliveryStores.HoldBoluses(
            boluses, new Bolus { Timestamp = Start.AddHours(20), Insulin = 0.1, Kind = BolusKind.Algorithm, DataSource = "b" });
        var reader = InsulinDeliveryReaders.Over(basalInjections: injections.Object, boluses: boluses.Object);

        var records = await reader.ReadBasalOfSourcesAsync(Start, Start.AddDays(1), ["a"], CancellationToken.None);
        var basal = await DeliverAsync(records, BasalScheduleAccess.NotReadable);

        basal.IsEstimated.Should().BeFalse();
    }

    /// <summary>A scheduled record is the profile's own rate, so beside a profile that was edited since it splits into nothing additional.</summary>
    [Fact]
    public async Task AMissingScheduledRate_IsFilledForATempAndNotForAScheduledRecord()
    {
        var temp = Temp(0, 1, 1.2);
        var scheduled = Temp(1, 2, 1.2);
        temp.ScheduledRate = scheduled.ScheduledRate = null;
        scheduled.Origin = TempBasalOrigin.Scheduled;

        await InsulinDeliveryReader.FillMissingScheduledRatesAsync([temp, scheduled], Flat(), CancellationToken.None);

        (temp.ScheduledRate, scheduled.ScheduledRate).Should().Be((1.0, null));
    }

    [Fact]
    public async Task AReadOfSomeSources_LeavesOutTheRecordsOfOthers()
    {
        var temps = new Mock<ITempBasalRepository>();
        PumpDeliveryStores.HoldTempBasals(temps, Temp(0, 1, 1.0, source: "a"), Temp(2, 3, 1.0, source: "b"), Temp(4, 5, 1.0));
        var injections = new Mock<IBasalInjectionRepository>();
        PumpDeliveryStores.HoldBasalInjections(injections, Dose(1, source: "a"), Dose(2, source: "b"), Dose(3));
        var reader = InsulinDeliveryReaders.Over(
            temps.Object, injections.Object, stateSpans: MockStateSpans.With(Suspension(6, 7)).Object);

        var some = await reader.ReadBasalOfSourcesAsync(Start, Start.AddDays(1), ["a"], CancellationToken.None);
        var all = await reader.ReadBasalOfSourcesAsync(Start, Start.AddDays(1), null, CancellationToken.None);

        some.TempBasals.Should().ContainSingle().Which.DataSource.Should().Be("a");
        some.InjectionsGiven.Should().ContainSingle().Which.DataSource.Should().Be("a");
        some.Suspensions.RecordedChanges.Should().HaveCount(2, "a suspension of any source stops the pump");
        (all.TempBasals.Count, all.InjectionsGiven.Count).Should().Be((3, 3));
    }

    [Fact]
    public async Task WhatLeftThePump_CountsTheScheduleBesideAnInjection()
    {
        var injections = new Mock<IBasalInjectionRepository>();
        PumpDeliveryStores.HoldBasalInjections(injections, Dose(-2), Dose(10));
        var reader = InsulinDeliveryReaders.Over(basalInjections: injections.Object, basalSegments: MockBasalSegments.Flat(1.0).Object);

        var pump = await reader.PumpDeliveredAsync(Start, Start.AddDays(1), 5000, CancellationToken.None);

        pump.BasalUnits.Should().BeApproximately(24, 1e-9);
        pump.UncountedTime.Should().Be(TimeSpan.Zero);
        injections.Invocations.Should().BeEmpty();
    }
}
