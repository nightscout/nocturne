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
/// UTC. The schedule gives 24 U a day and each day's boluses 6 U, so a complete day is 30 U.
/// </summary>
public partial class StatisticsControllerTests
{
    private static readonly TimeZoneInfo Auckland = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland");
    private static readonly DateTime NineOnThe15th = AucklandAt(15, 9);

    private static DateTime AucklandAt(int day, double hour) =>
        StatisticsService.PunchCardRange(new DateOnly(2026, 6, day), new DateOnly(2026, 6, day), Auckland).StartUtc.AddHours(hour);

    private static Bolus NoonBolus(int day, double units = 6) =>
        new() { Timestamp = AucklandAt(day, 12), Insulin = units, Kind = BolusKind.Manual };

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

    private async Task<(double? Average, int Days)> CompleteDaysAsync(DateTime? start = null, bool clamped = false)
    {
        var controller = CreateController(
            statisticsService: new StatisticsService(TimeProvider.System),
            timeProvider: new FakeTimeProvider(new DateTimeOffset(NineOnThe15th)));
        if (clamped)
            controller.HttpContext.RequestServices = TestRequestServices.HistoryClamped();

        var result = await controller.GetDailyBasalBolusRatios(
            start ?? AucklandAt(10, 0), AucklandAt(16, 0).AddMilliseconds(-1));

        var ratios = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<DailyBasalBolusRatioResponse>().Subject;
        return (ratios.CompleteDayAverageTdd, ratios.CompleteDays);
    }

    private static Bolus[] BolusesFromThe12thToThisMorning() =>
    [
        NoonBolus(12), NoonBolus(13), NoonBolus(14),
        new() { Timestamp = AucklandAt(15, 8), Insulin = 1, Kind = BolusKind.Manual },
    ];

    [Fact]
    public async Task CompleteDayAverage_LeavesOutTheTenantsTodayAndTheDaysWithOnlyASchedule()
    {
        SetupAucklander(BolusesFromThe12thToThisMorning());

        (await CompleteDaysAsync()).Should().Be(((double?)30, 3));
    }

    [Fact]
    public async Task CompleteDayAverage_LeavesOutADayWhoseBasalIsNotAllKnown()
    {
        var loopStartsAtNoonOnThe13th = new TempBasal
        {
            StartTimestamp = AucklandAt(13, 12),
            EndTimestamp = AucklandAt(13, 12.5),
            Rate = 1.0,
            ScheduledRate = 1.0,
            Origin = TempBasalOrigin.Algorithm,
        };
        SetupAucklander(BolusesFromThe12thToThisMorning(), temps: [loopStartsAtNoonOnThe13th]);

        (await CompleteDaysAsync()).Should().Be(((double?)30, 1), "only the 14th comes after the loop's first record");
    }

    [Fact]
    public async Task CompleteDayAverage_OfAPersonOnInjections_CountsTheDaysAfterTheFirstDose()
    {
        SetupAucklander(
            [NoonBolus(13, 10), NoonBolus(14, 10)],
            doses:
            [
                new BasalInjection { Timestamp = AucklandAt(13, 22), Units = 20 },
                new BasalInjection { Timestamp = AucklandAt(14, 22), Units = 20 },
            ]);

        (await CompleteDaysAsync()).Should().Be(((double?)30, 1));
    }

    [Fact]
    public async Task CompleteDayAverage_LeavesOutADayTheWindowHoldsOnlyPartOf()
    {
        SetupAucklander(BolusesFromThe12thToThisMorning());

        (await CompleteDaysAsync(start: AucklandAt(12, 6))).Should().Be(((double?)30, 2));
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
