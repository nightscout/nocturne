using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// The average over complete days of 10 to 15 June in Auckland, read at 09:00 on the 15th, which is still the 14th in
/// UTC. The schedule gives 24 U a day and a noon bolus 6 U, so a complete day is 30 U and one that lacks its boluses less.
/// </summary>
public partial class StatisticsControllerTests
{
    private static readonly TimeZoneInfo Auckland = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland");
    private static readonly DateTime NineOnThe15th = AucklandAt(15, 9);

    private static DateTime AucklandAt(int day, double hour) =>
        StatisticsService.PunchCardRange(new DateOnly(2026, 6, day), new DateOnly(2026, 6, day), Auckland).StartUtc.AddHours(hour);

    private static Bolus BolusAt(int day, double hour, double units, BolusKind kind = BolusKind.Manual) =>
        new() { Timestamp = AucklandAt(day, hour), Insulin = units, Kind = kind };

    private static Bolus NoonBolus(int day, double units = 6) => BolusAt(day, 12, units);

    private static TempBasal HalfHourTemp(int day, double hour) => new()
    {
        StartTimestamp = AucklandAt(day, hour),
        EndTimestamp = AucklandAt(day, hour + 0.5),
        Rate = 1.0,
        ScheduledRate = 1.0,
        Origin = TempBasalOrigin.Algorithm,
    };

    private static BasalInjection Dose(int day, double hour) => new() { Timestamp = AucklandAt(day, hour), Units = 20 };

    private void SetupAucklander(
        Bolus[] boluses, TempBasal[]? temps = null, BasalInjection[]? doses = null, double? scheduledRate = 1.0)
    {
        SetupEmptyTreatments();
        PumpDeliveryStores.HoldBoluses(_bolusRepoMock, boluses);
        PumpDeliveryStores.HoldTempBasals(_tempBasalRepoMock, temps ?? []);
        PumpDeliveryStores.HoldBasalInjections(_basalInjectionRepoMock, doses ?? []);
        PumpDeliveryStores.HoldPumpModeLikeTheRepository(_stateSpanRepoMock);
        _therapySettingsResolverMock
            .Setup(r => r.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Auckland.Id);
        _therapySettingsResolverMock
            .Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _basalSegmentsMock
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) =>
                AsAsync(scheduledRate is { } rate ? [new BasalSegment(from, to, rate, rate, "Default")] : []));
    }

    private async Task<(double? Average, int Days)> CompleteDaysAsync(
        DateTime? start = null, DateTime? end = null, DateTime? now = null, bool clamped = false)
    {
        var controller = CreateController(
            statisticsService: new StatisticsService(TimeProvider.System),
            timeProvider: new FakeTimeProvider(new DateTimeOffset(now ?? NineOnThe15th)));
        if (clamped)
            controller.HttpContext.RequestServices = TestRequestServices.HistoryClamped();

        var result = await controller.GetDailyBasalBolusRatios(
            start ?? AucklandAt(10, 0), (end ?? AucklandAt(16, 0)).AddMilliseconds(-1));

        var ratios = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<DailyBasalBolusRatioResponse>().Subject;
        return (ratios.CompleteDayAverageTdd, ratios.CompleteDays);
    }

    private static Bolus[] BolusesFromThe12thToThisMorning() =>
        [NoonBolus(12), NoonBolus(13), NoonBolus(14), BolusAt(15, 8, 1)];

    [Fact]
    public async Task CompleteDayAverage_LeavesOutTheTenantsTodayAndTheFirstDayOfTheRecords()
    {
        SetupAucklander(BolusesFromThe12thToThisMorning());

        (await CompleteDaysAsync()).Should().Be(((double?)30, 2), "the 13th and the 14th have records on both sides");
    }

    [Fact]
    public async Task CompleteDayAverage_LeavesOutTodayThoughARecordIsDatedTomorrow()
    {
        SetupAucklander([.. BolusesFromThe12thToThisMorning(), NoonBolus(16)]);

        (await CompleteDaysAsync(end: AucklandAt(17, 0))).Should().Be(((double?)30, 2));
    }

    [Fact]
    public async Task CompleteDayAverage_LeavesOutTheDayTheRecordsStopOn()
    {
        SetupAucklander([NoonBolus(11), NoonBolus(12), NoonBolus(13), BolusAt(14, 8, 2)]);

        (await CompleteDaysAsync()).Should().Be(((double?)30, 2));
    }

    [Fact]
    public async Task CompleteDayAverage_OfAPumpOnItsSchedule_LeavesOutTheDayItsFirstBolusIsLateOn()
    {
        SetupAucklander([BolusAt(12, 22, 2), NoonBolus(13), NoonBolus(14), BolusAt(15, 8, 1)]);

        (await CompleteDaysAsync()).Should().Be(((double?)30, 2));
    }

    [Fact]
    public async Task CompleteDayAverage_LeavesOutTheDaysOnBothSidesOfAHoleInTheRecords()
    {
        SetupAucklander(
            [NoonBolus(8), NoonBolus(9), NoonBolus(10), BolusAt(11, 8, 2), BolusAt(14, 20, 2), BolusAt(15, 8, 1)]);

        (await CompleteDaysAsync(start: AucklandAt(8, 0))).Should().Be(((double?)30, 2), "only the 9th and the 10th are whole");
    }

    [Fact]
    public async Task CompleteDayAverage_LeavesOutADayWhoseBasalIsNotAllKnown()
    {
        SetupAucklander(BolusesFromThe12thToThisMorning(), temps: [HalfHourTemp(13, 12)]);

        (await CompleteDaysAsync()).Should().Be(((double?)30, 1), "only the 14th comes after the loop's first record");
    }

    [Fact]
    public async Task CompleteDayAverage_TakesATempBasalAsTheRecordOfADayBesideIt()
    {
        SetupAucklander([NoonBolus(14)], temps: [HalfHourTemp(13, 12), HalfHourTemp(15, 2)]);

        (await CompleteDaysAsync()).Should().Be(((double?)30, 1));
    }

    [Fact]
    public async Task CompleteDayAverage_TakesAnInjectionAsTheRecordOfADayBesideIt()
    {
        SetupAucklander([NoonBolus(14, 10)], doses: [Dose(13, 22), Dose(14, 22), Dose(15, 8)]);

        (await CompleteDaysAsync()).Should().Be(((double?)30, 1));
    }

    [Fact]
    public async Task CompleteDayAverage_OfInjectionsWithNoBolus_IsNone()
    {
        SetupAucklander([], doses: [.. Enumerable.Range(10, 5).Select(day => Dose(day, 22)), Dose(15, 8)]);

        (await CompleteDaysAsync()).Should().Be(((double?)null, 0));
    }

    [Fact]
    public async Task CompleteDayAverage_OfTempBasalsWithNoBolus_IsNone()
    {
        SetupAucklander([], temps: [.. Enumerable.Range(10, 6).Select(day => HalfHourTemp(day, 2))]);

        (await CompleteDaysAsync()).Should().Be(((double?)null, 0));
    }

    [Fact]
    public async Task CompleteDayAverage_CountsADayWithAlgorithmBolusesOnly()
    {
        SetupAucklander(
        [
            .. Enumerable.Range(12, 3).Select(day => BolusAt(day, 12, 6, BolusKind.Algorithm)),
            BolusAt(15, 8, 1, BolusKind.Algorithm),
        ]);

        (await CompleteDaysAsync()).Should().Be(((double?)30, 2));
    }

    [Fact]
    public async Task CompleteDayAverage_TakesABolusOfNoUnitsForNone()
    {
        SetupAucklander([NoonBolus(11), NoonBolus(12), NoonBolus(13, units: 0), NoonBolus(14), BolusAt(15, 8, 1)]);

        (await CompleteDaysAsync()).Should().Be(((double?)null, 0), "nothing shows that the 13th is whole, nor the days beside it");
    }

    [Fact]
    public async Task CompleteDayAverage_LeavesOutADayTheWindowHoldsOnlyPartOf()
    {
        SetupAucklander(BolusesFromThe12thToThisMorning(), temps: [HalfHourTemp(11, 12)]);

        (await CompleteDaysAsync(start: AucklandAt(12, 6)))
            .Should().Be(((double?)30, 2), "the temp basal of the 11th starts before the window, so nothing shows that the 12th is whole");
    }

    [Fact]
    public async Task CompleteDayAverage_LeavesOutTheFirstDayOfTheWindowThoughATempBasalIsReadBeforeIt()
    {
        SetupAucklander(
            [NoonBolus(10), NoonBolus(11), .. BolusesFromThe12thToThisMorning()], temps: [HalfHourTemp(9, 12)]);

        (await CompleteDaysAsync()).Should().Be(((double?)30, 4), "the 11th to the 14th have records on both sides in the window");
    }

    [Fact]
    public async Task CompleteDayAverage_OfAWindowThatEndsYesterday_CountsTheDayBeforeIt()
    {
        SetupAucklander(BolusesFromThe12thToThisMorning());

        (await CompleteDaysAsync(end: AucklandAt(15, 0)))
            .Should().Be(((double?)30, 1), "no record of today is read, so nothing shows that the 14th is whole");
    }

    /// <summary>The 5th of April has 25 hours, and the schedule has no rate for the last of them.</summary>
    [Fact]
    public async Task CompleteDayAverage_OfADayWithTwentyFiveHours_ReadsItToItsOwnMidnight()
    {
        static DateTime Midnight(int day) =>
            StatisticsService.PunchCardRange(new DateOnly(2026, 4, day), new DateOnly(2026, 4, day), Auckland).StartUtc;
        (Midnight(6) - Midnight(5)).Should().Be(TimeSpan.FromHours(25));
        SetupAucklander(
            [.. Enumerable.Range(3, 5).Select(day => new Bolus { Timestamp = Midnight(day).AddHours(8), Insulin = 6, Kind = BolusKind.Manual })]);
        ReplaceSchedule(
            new BasalSegment(Mills(Midnight(1)), Mills(Midnight(6).AddHours(-1)), 1.0, 1.0, "Default"),
            new BasalSegment(Mills(Midnight(6)), Mills(Midnight(9)), 1.0, 1.0, "Default"));

        (await CompleteDaysAsync(start: Midnight(3), end: Midnight(8), now: Midnight(7).AddHours(9)))
            .Should().Be(((double?)30, 2), "the 4th and the 6th are whole");
    }

    [Fact]
    public async Task CompleteDayAverage_WithNothingRecorded_IsNoneThoughAScheduleIsInForce()
    {
        SetupAucklander([]);

        (await CompleteDaysAsync()).Should().Be(((double?)null, 0));
    }

    [Fact]
    public async Task CompleteDayAverage_WithBolusesAndNoKnownBasal_IsNone()
    {
        SetupAucklander(BolusesFromThe12thToThisMorning(), scheduledRate: null);

        (await CompleteDaysAsync()).Should().Be(((double?)null, 0));
    }

    [Fact]
    public async Task CompleteDayAverage_ForACallerLimitedTo24Hours_IsNone()
    {
        SetupAucklander(BolusesFromThe12thToThisMorning());

        (await CompleteDaysAsync(clamped: true)).Should().Be(((double?)null, 0));
    }
}
