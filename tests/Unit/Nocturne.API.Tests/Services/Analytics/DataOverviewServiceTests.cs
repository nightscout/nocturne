using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Tests.Shared.Mocks;
using System.Data.Common;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.Services;
using Nocturne.Infrastructure.Cache.Abstractions;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.API.Services.Caching;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// Unit tests for DataOverviewService.
/// Uses InMemory EF Core via TestDbContextFactory for realistic query execution.
/// </summary>
public class DataOverviewServiceTests : IDisposable
{
    private readonly NocturneDbContext _dbContext;
    private readonly DataOverviewService _service;
    private readonly Mock<ICacheService> _distributed = new();
    private int _contextsOpened;
    private readonly Mock<ITherapySettingsResolver> _therapySettings = new();
    private readonly CategoryReadContext _readContext = new();
    private readonly Mock<INocturneDbContextFactory> _factory = new();
    private readonly ListLogger<DataOverviewService> _logger = new();
    private readonly ListLogger<DataOverviewReader> _readerLogger = new();
    private SqliteTestDatabase? _sqlite;
    private readonly string _dbName = $"data_overview_{Guid.NewGuid()}";
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    // Well-known timestamps (UTC)
    // 2023-06-15 12:00:00 UTC = 1686830400000
    private const long June15_2023_Noon = 1686830400000L;
    // 2024-01-01 00:00:00 UTC = 1704067200000
    private const long Jan1_2024_Midnight = 1704067200000L;
    // 2024-06-15 12:00:00 UTC = 1718452800000
    private const long June15_2024_Noon = 1718452800000L;
    // 2024-12-31 23:00:00 UTC = 1735686000000
    private const long Dec31_2024_23h = 1735686000000L;
    // 2025-01-01 01:00:00 UTC = 1735693200000
    private const long Jan1_2025_01h = 1735693200000L;
    // A far-future timestamp, of the kind buggy uploaders emit.
    private static readonly DateTime June15_2162_Noon = new(2162, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    public DataOverviewServiceTests()
    {
        // Seed via a long-lived context; the service leases its own contexts from the factory.
        // Both share the same named InMemory store and tenant, so the service sees seeded data —
        // mirroring production, where the service queries through INocturneDbContextFactory.
        _dbContext = TestDbContextFactory.CreateInMemoryContext(_dbName);
        _dbContext.TenantId = TenantId;

        _factory.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref _contextsOpened);
                if (_sqlite is not null)
                    return _sqlite.CreateContext();
                var ctx = TestDbContextFactory.CreateInMemoryContext(_dbName);
                ctx.TenantId = TenantId;
                return ctx;
            });

        _therapySettings.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("UTC");
        var mockStatisticsService = new Mock<IStatisticsService>();
        mockStatisticsService
            .Setup(s => s.HourlyBandThresholds(It.IsAny<DiabetesPopulation>()))
            .Returns((DiabetesPopulation group) => new StatisticsService(TimeProvider.System).HourlyBandThresholds(group));

        var store = TestTenantCache.Distributed(new MemoryCache(new MemoryCacheOptions()));
        _distributed
            .Setup(c => c.GetAsync<EHbA1cTimelineResponse>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string key, CancellationToken ct) => store.GetAsync<EHbA1cTimelineResponse>(key, ct));
        _distributed
            .Setup(c => c.SetAsync(
                It.IsAny<string>(), It.IsAny<EHbA1cTimelineResponse>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns((string key, EHbA1cTimelineResponse value, TimeSpan? ttl, CancellationToken ct) =>
                store.SetAsync(key, value, ttl, ct));

        mockStatisticsService.WithRealTimeInRange();
        _service = new DataOverviewService(
            DataOverviewReaders.Over(_factory.Object, _readerLogger),
            new TenantClockResolver(_therapySettings.Object, _readContext, new ShareClockDouble(_therapySettings.Object), NullLogger<TenantClockResolver>.Instance),
            mockStatisticsService.Object,
            Mock.Of<IPatientRecordRepository>(),
            InsulinDeliveryReaders.OverFactory(_factory.Object),
            TestTenantCache.Create(distributed: _distributed.Object, tenantId: TenantId),
            TimeProvider.System, _logger
        );
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _sqlite?.Dispose();
    }

    /// <summary>
    /// Moves the service to a SQLite database whose commands <paramref name="interceptors"/> see, and returns a
    /// context to seed it through. The in-memory store runs no commands, and an interceptor of its queries costs
    /// a service provider for each instance, of the few EF allows a process.
    /// </summary>
    private NocturneDbContext UseSqlite(params IInterceptor[] interceptors)
    {
        _sqlite = TestDbContextFactory.CreateSqliteWithTenant(TenantId, interceptors: interceptors);
        return _sqlite.CreateContext();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(nameof(SensorGlucoseEntity))]
    [InlineData(nameof(MeterGlucoseEntity))]
    [InlineData(nameof(BolusEntity))]
    [InlineData(nameof(TempBasalEntity))]
    [InlineData(nameof(CarbIntakeEntity))]
    public async Task YearSummary_PreservesStandaloneResultsAndSourceFailures(string? failedSource)
    {
        await using var seed = failedSource is null ? UseSqlite() : UseSqlite(new FailedReads(failedSource));
        var timestamp = new DateTime(2024, 2, 29, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 80; i++)
        {
            seed.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = timestamp.AddMinutes(i), Mgdl = 81 + i });
            seed.MeterGlucose.Add(new MeterGlucoseEntity { Id = Guid.NewGuid(), Timestamp = timestamp.AddMinutes(i), Mgdl = 201 + i });
            seed.Boluses.AddRange(
                new BolusEntity { Id = Guid.NewGuid(), Timestamp = timestamp.AddMinutes(i), Insulin = 2.345, BolusKind = "Manual" },
                new BolusEntity { Id = Guid.NewGuid(), Timestamp = timestamp.AddMinutes(i), Insulin = 0.117, BolusKind = "Algorithm" });
            seed.TempBasals.Add(new TempBasalEntity { Id = Guid.NewGuid(), Timestamp = timestamp.AddMinutes(i), Rate = 1.13, Origin = "Pump" });
            seed.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.NewGuid(), Timestamp = timestamp.AddMinutes(i), Carbs = 30.257 });
        }
        await seed.SaveChangesAsync();

        var daily = await _service.GetDailySummaryAsync(2024);
        var gri = await _service.GetGriTimelineAsync(2024);
        var combined = await _service.GetYearSummaryAsync(2024);

        System.Text.Json.JsonSerializer.Serialize(combined.DailySummary).Should().Be(System.Text.Json.JsonSerializer.Serialize(daily));
        System.Text.Json.JsonSerializer.Serialize(combined.GriTimeline).Should().Be(System.Text.Json.JsonSerializer.Serialize(gri));
        if (failedSource is null)
        {
            gri.Periods.Should().ContainSingle();
            gri.Periods[0].AverageDailyCarbs.Should().NotBeNull();
            gri.Periods[0].TotalDailyDose.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task ADayAndAMonth_SayHowMuchOfTheirTimeWasPastTheSensorsRange()
    {
        var start = new DateTime(2024, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 80; i++)
            _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
            {
                Id = Guid.NewGuid(),
                Timestamp = start.AddMinutes(5 * i),
                Mgdl = i < 20 ? 401 : i < 28 ? 39 : 120,
                OutsideSensorRange = i < 20 ? "Above" : i < 28 ? "Below" : null,
            });
        for (var i = 0; i < 80; i++)
            _dbContext.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = start.AddMonths(1).AddMinutes(5 * i), Mgdl = 120 });
        await _dbContext.SaveChangesAsync();
        var service = _service;

        var days = (await service.GetDailySummaryAsync(2024)).Days;
        var months = (await service.GetGriTimelineAsync(2024)).Periods;

        days.Select(d => d.OutsideSensorRange).Should().Equal(new SensorRangeShare(10, 25), null);
        months.Select(m => m.OutsideSensorRange).Should().Equal(new SensorRangeShare(10, 25), null);
    }

    [Fact]
    public async Task YearSummary_DoesNotReuseRecordsAcrossRequests()
    {
        var timestamp = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Carbs = 10 });
        await _dbContext.SaveChangesAsync();
        (await _service.GetYearSummaryAsync(2024)).DailySummary!.Days[0].TotalCarbs.Should().Be(10);
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Carbs = 20 });
        await _dbContext.SaveChangesAsync();
        (await _service.GetYearSummaryAsync(2024)).DailySummary!.Days[0].TotalCarbs.Should().Be(30);
    }

    [Fact]
    public async Task YearSummary_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var action = () => _service.GetYearSummaryAsync(2024, cancellationToken: cancellation.Token);
        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetGriTimelineAsync_OverlappingTempBasalStreamsAreCountedOnce()
    {
        SeedGriReadings(2024, 6);
        _dbContext.TempBasals.AddRange(
            new TempBasalEntity
            {
                Id = Guid.NewGuid(),
                Timestamp = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc),
                EndTimestamp = new DateTime(2024, 6, 15, 13, 0, 0, DateTimeKind.Utc),
                Rate = 1,
                Device = "pump-a",
                Origin = "Pump",
                DataSource = "pump-a",
            },
            new TempBasalEntity
            {
                Id = Guid.NewGuid(),
                Timestamp = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc),
                EndTimestamp = new DateTime(2024, 6, 15, 13, 0, 0, DateTimeKind.Utc),
                Rate = 1,
                Device = "pump-b",
                Origin = "Pump",
                DataSource = "pump-b",
            });
        await _dbContext.SaveChangesAsync();

        var result = await ServiceWithBasalSchedule().GetGriTimelineAsync(2024);

        result.Periods.Should().ContainSingle().Which.TotalDailyDose.Should().Be(0.03);
        _dbContext.TempBasals.Remove(_dbContext.TempBasals.Single(t => t.Device == "pump-b"));
        await _dbContext.SaveChangesAsync();
        var singleStream = await ServiceWithBasalSchedule().GetGriTimelineAsync(2024);
        singleStream.Periods.Single().TotalDailyDose.Should().Be(result.Periods.Single().TotalDailyDose);
    }

    [Fact]
    public async Task GetGriTimelineAsync_SpanOnlySuspensionContributesNoBasal()
    {
        SeedGriReadings(2024, 6);
        await _dbContext.SaveChangesAsync();

        var result = await ServiceWithBasalSchedule(spanOnlySuspension: true).GetGriTimelineAsync(2024);

        result.Periods.Should().ContainSingle().Which.TotalDailyDose.Should().BeNull();
    }

    [Theory]
    [InlineData("2024-06-16T12:00:00Z", 0.07, 15 * 24 - 1)]
    [InlineData("2024-06-15T12:30:00Z", null, 0)]
    public async Task GetGriTimelineAsync_AveragesOverTheDaysThatAreOver(string now, double? expected, double missingHours)
    {
        SeedGriReadings(2024, 6);
        SeedCarbs(new DateTime(2024, 6, 10, 0, 0, 0, DateTimeKind.Utc));
        await _dbContext.SaveChangesAsync();

        var result = await ServiceWithBasalSchedule(time: At(now)).GetGriTimelineAsync(2024);

        result.Periods.Single().TotalDailyDose.Should().Be(expected, "the 1 U of 15 June counts once that day is over");
        result.Periods.Single().BasalScheduleMissingHours.Should().Be(missingHours, "one hour of the days that are over has a schedule");
    }

    [Theory]
    [InlineData("Manual")]
    [InlineData("Algorithm")]
    public async Task ARunningExtendedBolus_CountsInTheDayWithWhatItHasGiven(string kind)
    {
        SeedGriReadings(2024, 6);
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = new DateTime(2024, 6, 15, 23, 0, 0, DateTimeKind.Utc),
            Insulin = 6,
            ImmediateInsulin = 2,
            Duration = 240,
            BolusType = "Dual",
            BolusKind = kind,
        });
        await _dbContext.SaveChangesAsync();

        async Task<double?> DayAsync(string now) =>
            (await ServiceWithBasalSchedule(time: At(now)).GetDailySummaryAsync(2024)).Days.Single(d => d.TotalBolusUnits is not null).TotalBolusUnits;
        (await DayAsync("2024-06-15T23:30:00Z")).Should().Be(2.5);
        (await DayAsync("2024-06-16T01:00:00Z")).Should().Be(4);
        (await DayAsync("2024-06-16T03:00:00Z")).Should().Be(6);

        async Task<double> MonthAsync(string now) =>
            (await ServiceWithBasalSchedule(time: At(now)).GetGriTimelineAsync(2024)).Periods.Single().TotalDailyDose!.Value * 15;
        ((await MonthAsync("2024-06-16T03:00:00Z")) - (await MonthAsync("2024-06-16T01:00:00Z"))).Should().BeApproximately(2, 0.15);
    }

    [Fact]
    public async Task GetDailySummaryAsync_ScheduledDeliveryStopsAtNow()
    {
        SeedManualBolus(new DateTime(2024, 6, 15, 10, 0, 0, DateTimeKind.Utc));
        await _dbContext.SaveChangesAsync();

        var result = await ServiceWithBasalSchedule(time: At("2024-06-15T12:30:00Z")).GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle().Which.TotalBasalUnits.Should().Be(0.5);
    }

    [Fact]
    public async Task GetDailySummaryAsync_SaysForEachDayWhetherItsBasalIsExact_AndGivesADayOfScheduleOnlyNoRow()
    {
        SeedManualBolus(new DateTime(2024, 6, 15, 10, 0, 0, DateTimeKind.Utc));
        SeedManualBolus(new DateTime(2024, 6, 16, 10, 0, 0, DateTimeKind.Utc));
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2024, 6, 15, 13, 0, 0, DateTimeKind.Utc),
            Rate = 2,
            Origin = "Pump",
        });
        await _dbContext.SaveChangesAsync();

        var result = await ServiceWithBasalSchedule(allYear: true).GetDailySummaryAsync(2024);

        result.Days.Select(d => (d.Date, d.TotalBasalUnits, d.IsBasalEstimated)).Should().Equal(
            ("2024-06-15", 13, true), ("2024-06-16", 24, false));
    }

    [Fact]
    public async Task GetGriTimelineAsync_AveragesTheDaysTheDailySummaryTotals()
    {
        SeedGriReadings(2024, 6);
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2024, 6, 15, 13, 0, 0, DateTimeKind.Utc),
            Rate = 2,
            Origin = "Pump",
        });
        await _dbContext.SaveChangesAsync();

        var result = await ServiceWithBasalSchedule(allYear: true, time: At("2024-06-20T12:00:00Z")).GetGriTimelineAsync(2024);

        var period = result.Periods.Should().ContainSingle().Which;
        period.TotalDailyDose.Should().Be(5.74, "13 U on the 15th and 24 U on each of the next four days, over 19 days");
        period.IsBasalEstimated.Should().BeTrue("the days before the loop's first record have no known basal");
    }

    [Fact]
    public async Task GetDailySummaryAsync_WhenTheBasalReadFails_LeavesTheBasalUnknown()
    {
        await using var seed = UseSqlite(new FailedReads(nameof(TempBasalEntity)));
        var noon = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        seed.Boluses.Add(new BolusEntity { Id = Guid.NewGuid(), Timestamp = noon, Insulin = 4 });
        seed.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = noon,
            EndTimestamp = noon.AddHours(1),
            Rate = 1,
            Origin = "Pump",
        });
        await seed.SaveChangesAsync();

        var day = (await _service.GetDailySummaryAsync(2024)).Days.Should().ContainSingle().Which;

        (day.TotalBolusUnits, day.TotalBasalUnits, day.IsBasalEstimated).Should().Be(((double?)4, (double?)null, true));
    }

    [Fact]
    public async Task TwoCgmsWornTogether_AreOneStreamInEveryYearFigure()
    {
        SeedGriReadings(2024, 6);
        SeedGriReadings(2024, 6, mgdl: 240, source: "second-sensor", secondary: true);
        await _dbContext.SaveChangesAsync();

        (await _service.GetDailySummaryAsync(2024)).Days.Should().ContainSingle().Which.AverageGlucoseMgdl.Should().Be(120);
        (await _service.GetGriTimelineAsync(2024)).Periods.Should().ContainSingle()
            .Which.Should().Match<GriTimelinePeriod>(p => p.AverageGlucoseMgdl == 120 && p.ReadingCount == 72);
        (await _service.GetEHbA1cTimelineAsync(2024)).Points.Should().NotBeEmpty()
            .And.OnlyContain(p => p.WeightedAverageGlucoseMgdl == 120);
    }

    [Fact]
    public async Task ACgmAskedForByName_IsReadThoughItIsTheSecondaryStream()
    {
        SeedGriReadings(2024, 6);
        SeedGriReadings(2024, 6, mgdl: 240, source: "second-sensor", secondary: true);
        await _dbContext.SaveChangesAsync();
        string[] sources = ["second-sensor"];

        (await _service.GetDailySummaryAsync(2024, sources)).Days.Should().ContainSingle().Which.AverageGlucoseMgdl.Should().Be(240);
        (await _service.GetGriTimelineAsync(2024, sources)).Periods.Should().ContainSingle().Which.AverageGlucoseMgdl.Should().Be(240);
        (await _service.GetEHbA1cTimelineAsync(2024, sources)).Points.Should().NotBeEmpty()
            .And.OnlyContain(p => p.WeightedAverageGlucoseMgdl == 240);
    }

    [Fact]
    public async Task GetGriTimelineAsync_SourceFilterExcludesUnattributedSchedule()
    {
        SeedGriReadings(2024, 6);
        await _dbContext.SaveChangesAsync();

        var result = await ServiceWithBasalSchedule().GetGriTimelineAsync(2024, ["sensor"]);

        result.Periods.Single().TotalDailyDose.Should().BeNull();
        result.Periods.Single().IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task GetGriTimelineAsync_ABasalInjectionCountsInsteadOfTheSchedule()
    {
        SeedGriReadings(2024, 6);
        await _dbContext.SaveChangesAsync();

        var result = await ServiceWithBasalSchedule(injection: true).GetGriTimelineAsync(2024);

        result.Periods.Single().TotalDailyDose.Should().Be(0.33, "the 10 U injected over 30 days");
    }

    [Fact]
    public async Task GetGriTimelineAsync_SplitsScheduledDeliveryAcrossMonths()
    {
        SeedGriReadings(2024, 6);
        SeedGriReadings(2024, 7);
        SeedCarbs(new DateTime(2024, 6, 10, 0, 0, 0, DateTimeKind.Utc));
        SeedCarbs(new DateTime(2024, 7, 10, 0, 0, 0, DateTimeKind.Utc));
        await _dbContext.SaveChangesAsync();

        var result = await ServiceWithBasalSchedule(acrossMonths: true).GetGriTimelineAsync(2024);

        result.Periods.Should().HaveCount(2);
        result.Periods.Select(p => p.TotalDailyDose).Should().Equal(0.03, 0.03);
    }

    private static TimeProvider At(string now) =>
        new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public async Task AMonthAndADayWithNothingRecorded_HaveNoTotal()
    {
        SeedGriReadings(2024, 5);
        SeedGriReadings(2024, 6);
        SeedCarbs(new DateTime(2024, 6, 1, 12, 0, 0, DateTimeKind.Utc));
        await _dbContext.SaveChangesAsync();
        var service = ServiceWithBasalSchedule(allYear: true);

        var months = (await service.GetGriTimelineAsync(2024)).Periods;
        var days = (await service.GetDailySummaryAsync(2024)).Days.ToDictionary(d => d.Date);

        months.Select(p => p.TotalDailyDose).Should().Equal(null, 24);
        (days["2024-05-01"].TotalBasalUnits, days["2024-05-01"].TotalDailyDose).Should().Be((null, null));
        days["2024-06-01"].TotalDailyDose.Should().Be(24);
    }

    private void SeedCarbs(DateTime at) =>
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.NewGuid(), Timestamp = at, Carbs = 20 });

    private void SeedManualBolus(DateTime at) =>
        _dbContext.Boluses.Add(new BolusEntity { Id = Guid.NewGuid(), Timestamp = at, Insulin = 1, BolusKind = "Manual" });

    private void SeedGriReadings(int year, int month, double mgdl = 120, string source = "sensor", bool secondary = false)
    {
        var start = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 72; i++)
            _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
            {
                Id = Guid.NewGuid(),
                Timestamp = start.AddMinutes(i * 5),
                Mgdl = mgdl,
                DataSource = source,
                IsSecondaryStream = secondary,
            });
    }

    private DataOverviewService ServiceWithBasalSchedule(bool spanOnlySuspension = false, TimeProvider? time = null, bool injection = false, bool acrossMonths = false, bool allYear = false, DateTime? injectedAt = null)
    {
        var segments = new Mock<IBasalSegmentService>();
        segments.Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) => allYear ? new[] { new BasalSegment(from, to, 1, 1, "Default") }.ToAsyncEnumerable() : new[]
            {
                new BasalSegment((acrossMonths ? new DateTime(2024, 6, 30, 23, 0, 0, DateTimeKind.Utc) : new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc)).ToMills(), (acrossMonths ? new DateTime(2024, 7, 1, 1, 0, 0, DateTimeKind.Utc) : new DateTime(2024, 6, 15, 13, 0, 0, DateTimeKind.Utc)).ToMills(), 1, 1, "Default"),
            }.ToAsyncEnumerable());
        var temps = new Mock<ITempBasalRepository>();
        var tempBasalRecords = _dbContext.TempBasals.Select(e => new Nocturne.Core.Models.V4.TempBasal
        {
            Id = e.Id,
            StartTimestamp = e.Timestamp,
            EndTimestamp = e.EndTimestamp,
            Rate = e.Rate,
            Device = e.Device,
            DataSource = e.DataSource,
            Origin = Nocturne.Core.Models.V4.TempBasalOrigin.Manual,
        }).ToArray();
        PumpDeliveryStores.HoldTempBasals(temps, tempBasalRecords);
        var spans = new Mock<IStateSpanRepository>();
        if (spanOnlySuspension)
            PumpDeliveryStores.HoldPumpModeLikeTheRepository(spans,
                MockStateSpans.Suspension(
                    new DateTimeOffset(2024, 6, 15, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                    new DateTimeOffset(2024, 6, 15, 13, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()));
        else
            MockStateSpans.Hold(spans);
        var injections = new Mock<IBasalInjectionRepository>();
        injections.Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(injection ? [new Nocturne.Core.Models.V4.BasalInjection
            {
                Timestamp = injectedAt ?? new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc), Units = 10,
            }] : []);
        var reader = InsulinDeliveryReaders.Over(tempBasals: temps.Object, stateSpans: spans.Object,
            basalSegments: segments.Object, basalInjections: injections.Object, time: time);
        return new DataOverviewService(
            DataOverviewReaders.Over(_factory.Object, _readerLogger),
            new TenantClockResolver(_therapySettings.Object, _readContext, new ShareClockDouble(_therapySettings.Object), NullLogger<TenantClockResolver>.Instance),
            new Mock<IStatisticsService>().WithRealTimeInRange().Object,
            Mock.Of<IPatientRecordRepository>(),
            reader,
            TestTenantCache.Create(tenantId: TenantId),
            time ?? TimeProvider.System,
            NullLogger<DataOverviewService>.Instance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task YearSummary_PreservesTheOtherReportWhenOneContextFails(bool dailyFails)
    {
        // Reads basal from its own stores, so each report takes one context of the sequence.
        var service = ServiceWithBasalSchedule();
        var context = TestDbContextFactory.CreateInMemoryContext(_dbName);
        context.TenantId = TenantId;
        var sequence = _factory.SetupSequence(factory => factory.CreateAsync(It.IsAny<CancellationToken>()));
        if (dailyFails)
            sequence.ThrowsAsync(new TimeoutException("unavailable")).ReturnsAsync(context);
        else
            sequence.ReturnsAsync(context).ThrowsAsync(new TimeoutException("unavailable"));

        var result = await service.GetYearSummaryAsync(2024);
        (result.DailySummary is null).Should().Be(dailyFails);
        (result.GriTimeline is null).Should().Be(!dailyFails);
    }

    [Fact]
    public async Task YearSummary_UsesOneTimezoneForBothReports()
    {
        _therapySettings.SetupSequence(settings => settings.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Australia/Sydney")
            .ReturnsAsync("America/New_York");

        await _service.GetYearSummaryAsync(2024);

        _therapySettings.Verify(settings => settings.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Australia/Sydney", "2024-02-28T12:59:00Z", "2024-02-28T13:00:00Z", "2024-02-28,2024-02-29", 1, 2.45, 0.1, 2.55, 30.2)]
    [InlineData("America/New_York", "2024-11-03T05:30:00Z", "2024-11-03T06:30:00Z", "2024-11-03", 2, 4.9, 0.2, 5.1, 60.5)]
    [InlineData("America/New_York", "2024-03-10T06:30:00Z", "2024-03-10T07:30:00Z", "2024-03-10", 2, 4.9, 0.2, 5.1, 60.5)]
    [InlineData("Asia/Kathmandu", "2024-02-28T18:14:00Z", "2024-02-28T18:15:00Z", "2024-02-28,2024-02-29", 1, 2.45, 0.1, 2.55, 30.2)]
    [InlineData("Australia/Sydney", "2023-12-31T12:59:00Z", "2023-12-31T13:00:00Z", "2024-01-01", 1, 2.45, 0.1, 2.55, 30.2)]
    public async Task DailySummary_GroupsEveryRecordTypeAndMetricByLocalDay(
        string timezone, string first, string second, string dates, int count,
        double bolus, double basal, double tdd, double carbs)
    {
        _therapySettings.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(timezone);
        foreach (var timestamp in new[] { DateTimeOffset.Parse(first).UtcDateTime, DateTimeOffset.Parse(second).UtcDateTime })
        {
            _dbContext.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Mgdl = 100 });
            _dbContext.MeterGlucose.Add(new MeterGlucoseEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Mgdl = 200 });
            _dbContext.Boluses.AddRange(
                new BolusEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Insulin = 2.34, BolusKind = "Manual" },
                new BolusEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Insulin = 0.11, BolusKind = "Algorithm" });
            _dbContext.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Carbs = 30.25 });
            _dbContext.TempBasals.Add(new TempBasalEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Rate = 6, EndTimestamp = timestamp.AddMinutes(1), Origin = "Pump" });
            _dbContext.BolusCalculations.Add(new BolusCalculationEntity { Id = Guid.NewGuid(), Timestamp = timestamp });
            _dbContext.Notes.Add(new NoteEntity { Id = Guid.NewGuid(), Timestamp = timestamp });
            _dbContext.DeviceEvents.Add(new DeviceEventEntity { Id = Guid.NewGuid(), Timestamp = timestamp, EventType = "SiteChange" });
            _dbContext.StateSpans.Add(new StateSpanEntity { Id = Guid.NewGuid(), StartTimestamp = timestamp });
            _dbContext.ApsSnapshots.Add(new ApsSnapshotEntity { Id = Guid.NewGuid(), Timestamp = timestamp, AidAlgorithm = "Loop" });
            _dbContext.BGChecks.Add(new BGCheckEntity { Id = Guid.NewGuid(), Timestamp = timestamp });
        }
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Select(day => day.Date).Should().Equal(dates.Split(','));
        foreach (var day in result.Days)
        {
            day.Counts.Keys.Should().Equal("Glucose", "ManualBG", "Boluses", "CarbIntake", "BolusCalculations", "Notes", "DeviceEvents", "StateSpans", "DeviceStatus", "BGChecks", "TempBasals");
            day.Counts.Where(pair => pair.Key != "Boluses").Should().OnlyContain(pair => pair.Value == count);
            day.Counts["Boluses"].Should().Be(count * 2);
            day.TotalCount.Should().Be(count * 12);
            day.AverageGlucoseMgdl.Should().Be(150);
            day.TimeInRangePercent.Should().Be(0);
            day.TotalBolusUnits.Should().Be(bolus);
            day.TotalBasalUnits.Should().Be(basal);
            day.TotalDailyDose.Should().Be(tdd);
            day.TotalCarbs.Should().Be(carbs);
        }
    }

    #region GetAvailableYearsAsync Tests

    private static readonly GlycemicThresholds ServedThresholds = new()
    {
        VeryLow = 50,
        Low = 63,
        TargetBottom = 63,
        TargetTop = 140,
        High = 140,
        VeryHigh = 260,
    };

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_ServesTheBandEdgesTheStatisticsServiceClassifiesOn()
    {
        var statistics = new Mock<IStatisticsService>();
        statistics.Setup(s => s.HourlyBandThresholds(It.IsAny<DiabetesPopulation>())).Returns(ServedThresholds);
        var service = new DataOverviewService(
            DataOverviewReaders.Over(_factory.Object, _readerLogger),
            new TenantClockResolver(_therapySettings.Object, _readContext, new ShareClockDouble(_therapySettings.Object), NullLogger<TenantClockResolver>.Instance),
            statistics.Object,
            Mock.Of<IPatientRecordRepository>(),
            InsulinDeliveryReaders.OverFactory(_factory.Object),
            TestTenantCache.Create(tenantId: TenantId),
            TimeProvider.System, _logger);

        var result = await service.GetAvailableYearsAsync();

        result.Thresholds.Should().BeSameAs(ServedThresholds);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(TargetGroups.Default)]
    [InlineData(DiabetesPopulation.PregnancyType1)]
    [InlineData(DiabetesPopulation.Elderly)]
    public async Task GetAvailableYearsAsync_ServesTheBandEdgesOfThePersonsTargetGroup(DiabetesPopulation group)
    {
        var statistics = new Mock<IStatisticsService>();
        var bandsByGroup = Enum.GetValues<DiabetesPopulation>().ToDictionary(g => g, g => new GlycemicThresholds());
        statistics.Setup(s => s.HourlyBandThresholds(It.IsAny<DiabetesPopulation>()))
            .Returns((DiabetesPopulation g) => bandsByGroup[g]);
        var patientRecords = new Mock<IPatientRecordRepository>();
        patientRecords.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(group);
        var service = new DataOverviewService(
            DataOverviewReaders.Over(_factory.Object, _readerLogger),
            new TenantClockResolver(_therapySettings.Object, _readContext, new ShareClockDouble(_therapySettings.Object), NullLogger<TenantClockResolver>.Instance),
            statistics.Object,
            patientRecords.Object,
            InsulinDeliveryReaders.OverFactory(_factory.Object),
            TestTenantCache.Create(tenantId: TenantId),
            TimeProvider.System, _logger);

        var result = await service.GetAvailableYearsAsync();

        result.Thresholds.Should().BeSameAs(bandsByGroup[group]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_EmptyDb_ReturnsEmptyYearsAndSources()
    {
        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().BeEmpty();
        result.AvailableDataSources.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_SingleTableWithData_ReturnsCorrectYear()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().ContainSingle().Which.Should().Be(2024);
        result.AvailableDataSources.Should().ContainSingle().Which.Should().Be("dexcom");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_ServesTheCachedExtent_WithoutRereadingTheTables()
    {
        var service = new DataOverviewService(
            DataOverviewReaders.Over(_factory.Object, _readerLogger),
            new TenantClockResolver(_therapySettings.Object, _readContext, new ShareClockDouble(_therapySettings.Object), NullLogger<TenantClockResolver>.Instance),
            Mock.Of<IStatisticsService>(),
            Mock.Of<IPatientRecordRepository>(),
            InsulinDeliveryReaders.OverFactory(_factory.Object),
            TestTenantCache.Create(tenantId: TenantId),
            TimeProvider.System, _logger
        );

        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();
        await service.GetAvailableYearsAsync();

        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Jan1_2025_01h).UtcDateTime,
            Insulin = 5.0,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();
        var result = await service.GetAvailableYearsAsync();

        result.Years.Should().ContainSingle().Which.Should().Be(2024);
        result.AvailableDataSources.Should().ContainSingle().Which.Should().Be("dexcom");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_MultipleTablesSpanningYears_ReturnsFullRange()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2023_Noon).UtcDateTime,
            Mgdl = 100.0,
            DataSource = "dexcom"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Jan1_2025_01h).UtcDateTime,
            Insulin = 5.0,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().BeEquivalentTo([2023, 2024, 2025]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_FutureDatedRecord_StopsAtCurrentYear()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = June15_2162_Noon,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        var currentYear = DateTime.UtcNow.Year;
        result.Years.Should().BeEquivalentTo(
            Enumerable.Range(2024, currentYear - 2024 + 1));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_OnlyFutureDatedRecords_ReturnsCurrentYearOnly()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = June15_2162_Noon,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().ContainSingle().Which.Should().Be(DateTime.UtcNow.Year);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_DataSourcesCollectedCorrectly()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 1000).UtcDateTime,
            Insulin = 3.0,
            DataSource = "glooko"
        });
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 2000).UtcDateTime,
            Carbs = 30.0,
            DataSource = "dexcom"
        });
        _dbContext.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.NewGuid(),
            Category = "PumpMode",
            State = "Automatic",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 3000).UtcDateTime,
            Source = "medtronic"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.AvailableDataSources.Should().HaveCount(3);
        result.AvailableDataSources.Should().ContainInOrder("dexcom", "glooko", "medtronic");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_NullDataSourcesNotIncluded()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = null
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().ContainSingle().Which.Should().Be(2024);
        result.AvailableDataSources.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_StateSpansUseStartMills()
    {
        _dbContext.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.NewGuid(),
            Category = "PumpMode",
            State = "Automatic",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2023_Noon).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2023_Noon + 3600000).UtcDateTime,
            Source = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().ContainSingle().Which.Should().Be(2023);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_LegacyEntriesIncluded()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2023_Noon).UtcDateTime,
            Mgdl = 150.0,
            DataSource = "nightscout"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().ContainSingle().Which.Should().Be(2023);
        result.AvailableDataSources.Should().ContainSingle().Which.Should().Be("nightscout");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_ApsSnapshotsIncludedInYears()
    {
        _dbContext.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Device = "test-device",
            AidAlgorithm = "OpenAPS",
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().ContainSingle().Which.Should().Be(2024);
        result.AvailableDataSources.Should().BeEmpty();
    }

    #endregion

    #region GetDailySummaryAsync Tests

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_EmptyDb_ReturnsEmptyDays()
    {
        var result = await _service.GetDailySummaryAsync(2024);

        result.Year.Should().Be(2024);
        result.DataSources.Should().BeNull();
        result.Days.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_SingleGlucoseReading_ReturnsCorrectCountAndAverage()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 150.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Date.Should().Be("2024-06-15");
        day.Counts["Glucose"].Should().Be(1);
        day.TotalCount.Should().Be(1);
        day.AverageGlucoseMgdl.Should().Be(150.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_MultipleDataTypesOnSameDay_ReturnsAllCountsAndCorrectTotal()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Mgdl = 130.0,
            DataSource = "dexcom"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 600000).UtcDateTime,
            Insulin = 5.0,
            DataSource = "dexcom"
        });
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 900000).UtcDateTime,
            Carbs = 45.0,
            DataSource = "dexcom"
        });
        _dbContext.Notes.Add(new NoteEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 1200000).UtcDateTime,
            Text = "Feeling good",
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Date.Should().Be("2024-06-15");
        day.Counts["Glucose"].Should().Be(2);
        day.Counts["Boluses"].Should().Be(1);
        day.Counts["CarbIntake"].Should().Be(1);
        day.Counts["Notes"].Should().Be(1);
        day.TotalCount.Should().Be(5);
        day.AverageGlucoseMgdl.Should().Be(125.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_DataSourceFilter_OnlyMatchingRecords()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Mgdl = 200.0,
            DataSource = "glooko"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 600000).UtcDateTime,
            Insulin = 3.0,
            DataSource = "dexcom"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 900000).UtcDateTime,
            Insulin = 7.0,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["dexcom"]);

        result.DataSources.Should().BeEquivalentTo(["dexcom"]);
        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts["Glucose"].Should().Be(1);
        day.Counts["Boluses"].Should().Be(1);
        day.TotalCount.Should().Be(2);
        day.AverageGlucoseMgdl.Should().Be(120.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_MultipleDataSourceFilter_MatchesAll()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Mgdl = 200.0,
            DataSource = "glooko"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 600000).UtcDateTime,
            Insulin = 3.0,
            DataSource = "medtronic"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["dexcom", "glooko"]);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts["Glucose"].Should().Be(2);
        day.Counts.Should().NotContainKey("Boluses");
        day.AverageGlucoseMgdl.Should().Be(160.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_StateSpansUseStartMillsAndSource()
    {
        _dbContext.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.NewGuid(),
            Category = "PumpMode",
            State = "Automatic",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Source = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Date.Should().Be("2024-06-15");
        day.Counts["StateSpans"].Should().Be(1);
        day.TotalCount.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_StateSpansFilteredBySource()
    {
        _dbContext.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.NewGuid(),
            Category = "PumpMode",
            State = "Automatic",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Source = "glooko"
        });
        _dbContext.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.NewGuid(),
            Category = "PumpMode",
            State = "Manual",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Source = "medtronic"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["glooko"]);

        result.Days.Should().ContainSingle();
        result.Days[0].Counts["StateSpans"].Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_ApsSnapshotsExcludedWhenDataSourceFilterActive()
    {
        _dbContext.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Device = "test-device",
            AidAlgorithm = "OpenAPS",
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow,
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 1000).UtcDateTime,
            Mgdl = 100.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["dexcom"]);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts.Should().NotContainKey("DeviceStatus");
        day.TotalCount.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_ApsSnapshotsIncludedWithoutFilter()
    {
        _dbContext.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Device = "test-device",
            AidAlgorithm = "OpenAPS",
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts["DeviceStatus"].Should().Be(1);
        day.TotalCount.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_LegacyEntrySgv_CountedAsGlucose()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 140.0,
            DataSource = "nightscout"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts["Glucose"].Should().Be(1);
        day.AverageGlucoseMgdl.Should().Be(140.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_LegacyEntryMbg_CountedAsManualBGAndContributesToAverage()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 160.0,
            DataSource = "nightscout"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        // Former mbg entries now come through as SensorGlucose
        day.Counts["Glucose"].Should().Be(1);
        day.AverageGlucoseMgdl.Should().Be(160.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_MixedSensorAndLegacySgv_CombinedGlucoseAverage()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 100.0,
            DataSource = "dexcom"
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Mgdl = 200.0,
            DataSource = "nightscout"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        var day = result.Days[0];
        day.Counts["Glucose"].Should().Be(2);
        day.AverageGlucoseMgdl.Should().Be(150.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_DataOutsideYearExcluded()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2023_Noon).UtcDateTime,
            Mgdl = 100.0,
            DataSource = "dexcom"
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 200.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        result.Days[0].Date.Should().Be("2024-06-15");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_DataSourceFilterWithNoMatches_ReturnsEmptyDays()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["nonexistent-source"]);

        result.Days.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_YearBoundary_Dec31ToJan1()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Dec31_2024_23h).UtcDateTime,
            Mgdl = 110.0,
            DataSource = "dexcom"
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Jan1_2025_01h).UtcDateTime,
            Mgdl = 130.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result2024 = await _service.GetDailySummaryAsync(2024);
        var result2025 = await _service.GetDailySummaryAsync(2025);

        result2024.Days.Should().ContainSingle();
        result2024.Days[0].Date.Should().Be("2024-12-31");
        result2024.Days[0].AverageGlucoseMgdl.Should().Be(110.0);

        result2025.Days.Should().ContainSingle();
        result2025.Days[0].Date.Should().Be("2025-01-01");
        result2025.Days[0].AverageGlucoseMgdl.Should().Be(130.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_MultipleDays_OrderedByDate()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 100.0
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Jan1_2024_Midnight).UtcDateTime,
            Mgdl = 200.0
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().HaveCount(2);
        result.Days[0].Date.Should().Be("2024-01-01");
        result.Days[1].Date.Should().Be("2024-06-15");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_GlucoseAverageRoundedToOneDecimal()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 100.0
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Mgdl = 133.0
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 600000).UtcDateTime,
            Mgdl = 150.0
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        // Average of (100 + 133 + 150) / 3 = 127.666... -> rounded to 127.7
        result.Days[0].AverageGlucoseMgdl.Should().Be(127.7);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_MeterGlucoseContributesToGlucoseAverage()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 100.0,
            DataSource = "dexcom"
        });
        _dbContext.MeterGlucose.Add(new MeterGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Mgdl = 200.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts["Glucose"].Should().Be(1);
        day.Counts["ManualBG"].Should().Be(1);
        // Average includes both sensor and meter: (100 + 200) / 2 = 150
        day.AverageGlucoseMgdl.Should().Be(150.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_BolusCalculationsAndDeviceEvents_CountedCorrectly()
    {
        _dbContext.BolusCalculations.Add(new BolusCalculationEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            DataSource = "glooko"
        });
        _dbContext.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 1000).UtcDateTime,
            EventType = "SiteChange",
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts["BolusCalculations"].Should().Be(1);
        day.Counts["DeviceEvents"].Should().Be(1);
        day.TotalCount.Should().Be(2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_LegacyEntriesFilteredByDataSource()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "nightscout"
        });
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Mgdl = 180.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["nightscout"]);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts["Glucose"].Should().Be(1);
        day.AverageGlucoseMgdl.Should().Be(120.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_NoGlucoseData_AverageIsNull()
    {
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 5.0,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.AverageGlucoseMgdl.Should().BeNull();
        day.Counts["Boluses"].Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_BGChecks_CountedAndFilteredByDataSource()
    {
        await SeedTwoBGChecksAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts["BGChecks"].Should().Be(2);
        day.TotalCount.Should().Be(2);

        var filtered = await _service.GetDailySummaryAsync(2024, ["contour"]);

        filtered.Days.Should().ContainSingle();
        filtered.Days[0].Counts["BGChecks"].Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_BGChecks_ContributeYearAndDataSources()
    {
        await SeedTwoBGChecksAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().ContainSingle().Which.Should().Be(2024);
        result.AvailableDataSources.Should().BeEquivalentTo(["accu-chek", "contour"]);
    }

    private async Task SeedTwoBGChecksAsync()
    {
        _dbContext.BGChecks.Add(new BGCheckEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Glucose = 96.0,
            DataSource = "contour"
        });
        _dbContext.BGChecks.Add(new BGCheckEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 600000).UtcDateTime,
            Glucose = 143.0,
            DataSource = "accu-chek"
        });
        await _dbContext.SaveChangesAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_TempBasals_CountedByStartTimestamp()
    {
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 3600000).UtcDateTime,
            Rate = 1.0,
            Origin = "Scheduled",
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.Counts["TempBasals"].Should().Be(1);
        day.TotalCount.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_NonPrimaryBGCheckAndTempBasal_ExcludedFromCounts()
    {
        var bgCheckId = Guid.NewGuid();
        var tempBasalId = Guid.NewGuid();

        _dbContext.BGChecks.Add(new BGCheckEntity
        {
            Id = bgCheckId,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Glucose = 96.0,
            DataSource = "contour"
        });
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = tempBasalId,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Rate = 1.0,
            Origin = "Scheduled",
            DataSource = "glooko"
        });
        _dbContext.Notes.Add(new NoteEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Text = "anchors the day",
            DataSource = "glooko"
        });
        await DuplicateGroups.LinkAsync(_dbContext, RecordType.BGCheck, primary: null, bgCheckId);
        await DuplicateGroups.LinkAsync(_dbContext, RecordType.TempBasal, primary: null, tempBasalId);

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        result.Days[0].Counts.Should().NotContainKeys("BGChecks", "TempBasals");
        result.Days[0].TotalCount.Should().Be(1);
    }

    #endregion

    #region Insulin Totals Tests

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_BolusInsulin_CalculatedCorrectly()
    {
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 5.5,
            DataSource = "glooko"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Insulin = 3.2,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBolusUnits.Should().Be(8.7);
        day.TotalBasalUnits.Should().BeNull();
        day.TotalDailyDose.Should().Be(8.7);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_AlgorithmBoluses_CountAsBolusNotBasal()
    {
        // Two algorithm boluses: 0.3U + 0.5U = 0.8U total bolus
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 0.3,
            BolusKind = "Algorithm",
            Automatic = true,
            DataSource = "glooko"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Insulin = 0.5,
            BolusKind = "Algorithm",
            Automatic = true,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBolusUnits.Should().Be(0.8);
        day.TotalBasalUnits.Should().BeNull();
        day.TotalDailyDose.Should().Be(0.8);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_BasalFromTempBasals_CalculatedFromRateAndDuration()
    {
        // TempBasal: 1.0 U/hr for 1 hour (3600000ms) = 1.0U
        // TempBasal: 0.5 U/hr for 30 min (1800000ms) = 0.25U
        // Total: 1.25U
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 3600000).UtcDateTime,
            Rate = 1.0,
            Origin = "Scheduled",
            DataSource = "glooko"
        });
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 3600000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 5400000).UtcDateTime,
            Rate = 0.5,
            Origin = "Algorithm",
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBasalUnits.Should().Be(1.25);
        day.TotalDailyDose.Should().Be(1.25);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_TempBasalWithoutAnEnd_RunsUntilTheNextOne()
    {
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            EndTimestamp = null,
            Rate = 1.2,
            Origin = "Algorithm",
            DataSource = "glooko"
        });
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 3600000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 7200000).UtcDateTime,
            Rate = 0,
            Origin = "Algorithm",
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBasalUnits.Should().Be(1.2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_AlgorithmBolusAndTempBasal_SplitIntoBolusAndBasal()
    {
        // Algorithm bolus: 0.5U is bolus; TempBasal: 1.0 U/hr for 1hr = 1.0U is basal
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 0.5,
            BolusKind = "Algorithm",
            Automatic = true,
            DataSource = "glooko"
        });
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 3600000).UtcDateTime,
            Rate = 1.0,
            Origin = "Scheduled",
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBolusUnits.Should().Be(0.5);
        day.TotalBasalUnits.Should().Be(1.0);
        day.TotalDailyDose.Should().Be(1.5);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_MultipleBoluses_AllCountAsBolus()
    {
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 5.0,
            DataSource = "glooko"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Insulin = 10.0,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBolusUnits.Should().Be(15.0);
        day.TotalDailyDose.Should().Be(15.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_NoInsulinData_InsulinFieldsNull()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120.0,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBolusUnits.Should().BeNull();
        day.TotalBasalUnits.Should().BeNull();
        day.TotalDailyDose.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_InsulinFilteredByDataSource()
    {
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 5.0,
            DataSource = "dexcom"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Insulin = 10.0,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["dexcom"]);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBolusUnits.Should().Be(5.0);
        day.TotalDailyDose.Should().Be(5.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_AlgorithmBoluses_AddToManualBolusForTdd()
    {
        // Bolus: 5U, Algorithm bolus: 2.5U -> bolus 7.5U, TDD = 7.5U
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 5.0,
            DataSource = "glooko"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Insulin = 2.5,
            BolusKind = "Algorithm",
            Automatic = true,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBolusUnits.Should().Be(7.5);
        day.TotalBasalUnits.Should().BeNull();
        day.TotalDailyDose.Should().Be(7.5);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_BasalFromTempBasals_CombinedWithBolusForTdd()
    {
        // Bolus: 5U, TempBasal: 2.0 U/hr for 5hr = 10U -> TDD = 15U
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 5.0,
            DataSource = "glooko"
        });
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 18000000).UtcDateTime, // 5 hours
            Rate = 2.0,
            Origin = "Scheduled",
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalBolusUnits.Should().Be(5.0);
        day.TotalBasalUnits.Should().Be(10.0);
        day.TotalDailyDose.Should().Be(15.0);
    }

    /// <summary>One hour at 3 U/h over a schedule of 1 U/h: 1 U of basal and 2 U of bolus, beside a bolus of 4 U.</summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task TheYear_AddsAnExtendedBolusGivenAsATempBasalToTheBolusesAndTheDose()
    {
        var noon = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime;
        SeedGriReadings(2024, 6);
        _dbContext.Boluses.Add(new BolusEntity { Id = Guid.NewGuid(), Timestamp = noon, Insulin = 4 });
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = noon,
            EndTimestamp = noon.AddHours(1),
            Rate = 3,
            ScheduledRate = 1,
            Origin = "ExtendedBolus",
        });
        await _dbContext.SaveChangesAsync();

        var day = (await _service.GetDailySummaryAsync(2024)).Days.Single(d => d.Date == "2024-06-15");
        var june = (await _service.GetGriTimelineAsync(2024)).Periods.Single();

        (day.TotalBolusUnits, day.TotalBasalUnits, day.TotalDailyDose).Should().Be((6, 1, 7));
        june.TotalDailyDose.Should().Be(0.23, "7 U over the 30 days of June");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ADayWithBasalOnly_HasNoBolusTotal()
    {
        var day = (await ServiceWithBasalSchedule(injection: true).GetDailySummaryAsync(2024)).Days.Single();

        (day.TotalBasalUnits, day.TotalBolusUnits, day.TotalDailyDose).Should().Be((10, null, 10));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ADoseAtTheNewYear_CountsInTheYearItBegins()
    {
        var service = ServiceWithBasalSchedule(injection: true, injectedAt: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        (await service.GetDailySummaryAsync(2024)).Days.Should().BeEmpty();
        (await service.GetDailySummaryAsync(2025)).Days.Single().TotalBasalUnits.Should().Be(10);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetGriTimelineAsync_UnknownBasalOfToday_LeavesTheDaysThatAreOverExact()
    {
        SeedGriReadings(2024, 6);
        SeedCarbs(new DateTime(2024, 6, 10, 12, 0, 0, DateTimeKind.Utc));
        _dbContext.TempBasals.AddRange(
            new TempBasalEntity
            {
                Id = Guid.NewGuid(),
                Timestamp = new DateTime(2024, 5, 31, 12, 0, 0, DateTimeKind.Utc),
                EndTimestamp = new DateTime(2024, 5, 31, 13, 0, 0, DateTimeKind.Utc),
                Rate = 1,
                Origin = "Manual",
            },
            new TempBasalEntity
            {
                Id = Guid.NewGuid(),
                Timestamp = new DateTime(2024, 6, 20, 8, 0, 0, DateTimeKind.Utc),
                EndTimestamp = new DateTime(2024, 6, 20, 9, 0, 0, DateTimeKind.Utc),
                Rate = null,
                Origin = "Manual",
            });
        await _dbContext.SaveChangesAsync();

        var june = (await ServiceWithBasalSchedule(allYear: true, time: At("2024-06-20T12:00:00Z")).GetGriTimelineAsync(2024))
            .Periods.Single(p => p.TotalDailyDose is not null);

        (june.TotalDailyDose, june.IsBasalEstimated).Should().Be((24, false));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_AlgorithmBoluses_FilteredByDataSource()
    {
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 0.5,
            BolusKind = "Algorithm",
            Automatic = true,
            DataSource = "glooko"
        });
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Insulin = 0.3,
            BolusKind = "Algorithm",
            Automatic = true,
            DataSource = "medtronic"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["glooko"]);

        result.Days.Should().ContainSingle();
        result.Days[0].TotalBolusUnits.Should().Be(0.5);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_BasalTempBasals_FilteredByDataSource()
    {
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 3600000).UtcDateTime,
            Rate = 1.0,
            Origin = "Scheduled",
            DataSource = "glooko"
        });
        _dbContext.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 3900000).UtcDateTime,
            Rate = 0.8,
            Origin = "Algorithm",
            DataSource = "medtronic"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["glooko"]);

        result.Days.Should().ContainSingle();
        result.Days[0].TotalBasalUnits.Should().Be(1.0);
    }

    #endregion

    #region Carb Totals Tests

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_CarbTotals_CalculatedCorrectly()
    {
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Carbs = 45.0,
            DataSource = "mylife"
        });
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 3600000).UtcDateTime, // 1 hour later, same day
            Carbs = 30.5,
            DataSource = "mylife"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        var day = result.Days[0];
        day.TotalCarbs.Should().Be(75.5);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_NoCarbData_CarbFieldNull()
    {
        _dbContext.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Mgdl = 120,
            DataSource = "dexcom"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Should().ContainSingle();
        result.Days[0].TotalCarbs.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_CarbsFilteredByDataSource()
    {
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Carbs = 50.0,
            DataSource = "mylife"
        });
        _dbContext.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon + 300000).UtcDateTime,
            Carbs = 25.0,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024, ["mylife"]);

        result.Days.Should().ContainSingle();
        result.Days[0].TotalCarbs.Should().Be(50.0);
    }

    #endregion

    #region Time In Range Tests

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_WithGlucoseReadings_ComputesTimeInRangePercent()
    {
        // Arrange: 4 readings on June 15, 2024 — 3 in range (70-180), 1 high (250)
        var baseTime = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime;
        _dbContext.SensorGlucose.AddRange(
            new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = baseTime, Mgdl = 100.0, DataSource = "dexcom" },
            new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = baseTime.AddMinutes(5), Mgdl = 120.0, DataSource = "dexcom" },
            new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = baseTime.AddMinutes(10), Mgdl = 150.0, DataSource = "dexcom" },
            new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = baseTime.AddMinutes(15), Mgdl = 250.0, DataSource = "dexcom" }
        );
        await _dbContext.SaveChangesAsync();

        // Act
        var result = await _service.GetDailySummaryAsync(2024);

        // Assert
        var june15 = result.Days.FirstOrDefault(d => d.Date == "2024-06-15");
        june15.Should().NotBeNull();
        june15!.TimeInRangePercent.Should().BeApproximately(75.0, 0.1); // 3 of 4 readings in range
    }

    private DataOverviewService ServiceForGroup(DiabetesPopulation group, out Mock<IPatientRecordRepository> patientRecords)
    {
        patientRecords = new Mock<IPatientRecordRepository>();
        patientRecords.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(group);
        return new DataOverviewService(
            DataOverviewReaders.Over(_factory.Object, _readerLogger),
            new TenantClockResolver(_therapySettings.Object, _readContext, new ShareClockDouble(_therapySettings.Object), NullLogger<TenantClockResolver>.Instance),
            new StatisticsService(TimeProvider.System),
            patientRecords.Object,
            InsulinDeliveryReaders.OverFactory(_factory.Object),
            TestTenantCache.Create(tenantId: TenantId),
            TimeProvider.System, _logger);
    }

    private async Task SeedDayOf150Async()
    {
        var baseTime = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime;
        for (var i = 0; i < 12; i++)
            _dbContext.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = baseTime.AddMinutes(i * 5), Mgdl = 150.0, DataSource = "dexcom" });
        await _dbContext.SaveChangesAsync();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(TargetGroups.Default, 100.0)]
    [InlineData(DiabetesPopulation.PregnancyType1, 0.0)]
    public async Task GetDailySummaryAsync_JudgesADaysTimeInRangeByThePersonsTargetGroup(DiabetesPopulation group, double expected)
    {
        await SeedDayOf150Async();
        var service = ServiceForGroup(group, out var patientRecords);

        var result = await service.GetDailySummaryAsync(2024);

        result.Days.Single(d => d.Date == "2024-06-15").TimeInRangePercent.Should().Be(expected);
        patientRecords.Verify(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_ReadsTheTargetGroupOnceForTheWholeYear()
    {
        var baseTime = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime;
        for (var day = 0; day < 3; day++)
            _dbContext.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = baseTime.AddDays(day), Mgdl = 150.0, DataSource = "dexcom" });
        await _dbContext.SaveChangesAsync();
        var service = ServiceForGroup(DiabetesPopulation.PregnancyType1, out var patientRecords);

        var result = await service.GetDailySummaryAsync(2024);

        result.Days.Where(d => d.TimeInRangePercent is not null).Should().HaveCount(3);
        patientRecords.Verify(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// The GRI is defined on the consensus edges, so a month of 150 mg/dL scores the same under a
    /// target group whose range tops out at 140, though the daily summary judges it out of range there.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetGriTimelineAsync_ScoresTheSameWhateverTheTargetGroup()
    {
        var baseTime = new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 100; i++)
            _dbContext.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = baseTime.AddMinutes(i * 5), Mgdl = 150.0, DataSource = "dexcom" });
        await _dbContext.SaveChangesAsync();

        var standard = await ServiceForGroup(TargetGroups.Default, out _).GetGriTimelineAsync(2024);
        var pregnancy = await ServiceForGroup(DiabetesPopulation.PregnancyType1, out _).GetGriTimelineAsync(2024);

        standard.Periods.Should().ContainSingle();
        pregnancy.Periods.Should().ContainSingle();
        pregnancy.Periods[0].Gri.Should().BeEquivalentTo(standard.Periods[0].Gri);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_WeighsADayMixingSensorCadencesByTime()
    {
        var baseTime = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime;
        for (var i = 0; i < 60; i++)
            _dbContext.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = baseTime.AddMinutes(i), Mgdl = 120.0, DataSource = "dexcom" });
        for (var i = 0; i < 12; i++)
            _dbContext.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = baseTime.AddMinutes(60 + i * 5), Mgdl = 250.0, DataSource = "dexcom" });
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2024);

        result.Days.Single(d => d.Date == "2024-06-15").TimeInRangePercent.Should().Be(50.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_DayWithNoGlucose_TimeInRangeIsNull()
    {
        // Arrange: only a bolus, no glucose
        _dbContext.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(June15_2024_Noon).UtcDateTime,
            Insulin = 5.0,
            DataSource = "glooko"
        });
        await _dbContext.SaveChangesAsync();

        // Act
        var result = await _service.GetDailySummaryAsync(2024);

        // Assert
        var june15 = result.Days.FirstOrDefault(d => d.Date == "2024-06-15");
        june15.Should().NotBeNull();
        june15!.TimeInRangePercent.Should().BeNull();
    }

    #endregion

    #region eHbA1c timeline cache

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetEHbA1cTimelineAsync_ServesTheTenantCache()
    {
        var first = await _service.GetEHbA1cTimelineAsync(2024);
        var second = await _service.GetEHbA1cTimelineAsync(2024);

        second.Should().BeEquivalentTo(first);
        _contextsOpened.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetEHbA1cTimelineAsync_ConcurrentColdReads_BuildTheTimelineOnce()
    {
        var held = new TaskCompletionSource<NocturneDbContext>();
        _factory.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref _contextsOpened);
                return new ValueTask<NocturneDbContext>(held.Task);
            });

        var reads = Enumerable.Range(0, 8).Select(_ => _service.GetEHbA1cTimelineAsync(2024)).ToList();
        var context = TestDbContextFactory.CreateInMemoryContext(_dbName);
        context.TenantId = TenantId;
        held.SetResult(context);
        var results = await Task.WhenAll(reads).WaitAsync(Eventually.DefaultPatience);

        _contextsOpened.Should().Be(1);
        results.Should().AllSatisfy(r => r.Should().BeSameAs(results[0]));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0, 1)]
    [InlineData(-1, 24 * 14)]
    public async Task GetEHbA1cTimelineAsync_CachesTheCurrentYearForAnHourAndEarlierYearsForAFortnight(
        int yearOffset, int ttlHours)
    {
        await _service.GetEHbA1cTimelineAsync(DateTime.UtcNow.Year + yearOffset);

        _distributed.Verify(
            c => c.SetAsync(
                It.IsAny<string>(),
                It.IsAny<EHbA1cTimelineResponse>(),
                TimeSpan.FromHours(ttlHours),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetEHbA1cTimelineAsync_MeterGlucoseQueryFails_ReturnsSensorPointsUncached()
    {
        await using var seed = UseSqlite(new FailedReads(nameof(MeterGlucoseEntity)));
        await SeedGlucoseAsync(seed, sensorMgdl: 154.0, meterMgdl: 400.0);

        var result = await _service.GetEHbA1cTimelineAsync(2025);

        result.Points.Should().NotBeEmpty()
            .And.OnlyContain(p => p.WeightedAverageGlucoseMgdl == 154.0 && p.ReadingCount == 30);
        VerifyTimelineNeverCached();
        await _service.GetEHbA1cTimelineAsync(2025);
        _contextsOpened.Should().Be(2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetEHbA1cTimelineAsync_SensorGlucoseQueryFails_ThrowsRatherThanUsingFingersticks()
    {
        await using var seed = UseSqlite(new FailedReads(nameof(SensorGlucoseEntity)));
        await SeedGlucoseAsync(seed, sensorMgdl: 154.0, meterMgdl: 400.0);

        var timeline = () => _service.GetEHbA1cTimelineAsync(2025);

        await timeline.Should().ThrowAsync<TimeoutException>();
        VerifyTimelineNeverCached();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetEHbA1cTimelineAsync_NoCgmData_EstimatesFromFingersticks()
    {
        await SeedGlucoseAsync(_dbContext, sensorMgdl: null, meterMgdl: 154.0);

        var result = await _service.GetEHbA1cTimelineAsync(2025);

        result.Points.Should().NotBeEmpty()
            .And.OnlyContain(p => p.WeightedAverageGlucoseMgdl == 154.0 && p.ReadingCount == 30);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetEHbA1cTimelineAsync_RequestCancelled_ThrowsAndCachesNothing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var cancelled = () => _service.GetEHbA1cTimelineAsync(2025, cancellationToken: cts.Token);

        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        VerifyTimelineNeverCached();
    }

    #endregion

    #region Source failure and cancellation

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_SensorGlucoseQueryFails_WithholdsAveragesAndKeepsTheRest()
    {
        await using var seed = UseSqlite(new FailedReads(nameof(SensorGlucoseEntity)));
        await SeedGlucoseAsync(seed, sensorMgdl: 154.0, meterMgdl: 400.0);
        seed.Boluses.Add(new BolusEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = new DateTime(2025, 6, 1, 13, 0, 0, DateTimeKind.Utc),
            Insulin = 4.0,
            DataSource = "pump"
        });
        await seed.SaveChangesAsync();

        var result = await _service.GetDailySummaryAsync(2025);

        result.Days.Should().NotBeEmpty()
            .And.OnlyContain(d => d.AverageGlucoseMgdl == null && d.TimeInRangePercent == null);
        result.Days.Should().Contain(d => d.Counts.ContainsKey("ManualBG"));
        result.Days.Should().Contain(d => d.TotalBolusUnits == 4.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetDailySummaryAsync_MeterGlucoseQueryFails_KeepsSensorAveragesAndTimeInRange()
    {
        await using var seed = UseSqlite(new FailedReads(nameof(MeterGlucoseEntity)));
        await SeedGlucoseAsync(seed, sensorMgdl: 154.0, meterMgdl: 400.0);

        var result = await _service.GetDailySummaryAsync(2025);

        result.Days.Should().NotBeEmpty()
            .And.OnlyContain(d => d.AverageGlucoseMgdl == 154.0 && d.TimeInRangePercent == 100.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetGriTimelineAsync_MeterGlucoseQueryFails_KeepsSensorPeriods()
    {
        await using var seed = UseSqlite(new FailedReads(nameof(MeterGlucoseEntity)));
        await SeedGlucoseAsync(seed, sensorMgdl: 154.0, meterMgdl: 400.0, readings: 72);

        var result = await _service.GetGriTimelineAsync(2025);

        result.Periods.Should().ContainSingle()
            .Which.Should().Match<GriTimelinePeriod>(p => p.AverageGlucoseMgdl == 154.0 && p.ReadingCount == 72);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetGriTimelineAsync_SensorGlucoseQueryFails_WithholdsEveryPeriod()
    {
        await using var seed = UseSqlite(new FailedReads(nameof(SensorGlucoseEntity)));
        await SeedGlucoseAsync(seed, sensorMgdl: 154.0, meterMgdl: 400.0, readings: 72);

        var result = await _service.GetGriTimelineAsync(2025);

        result.Periods.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetGriTimelineAsync_NoCgmData_ScoresFromFingersticks()
    {
        await SeedGlucoseAsync(_dbContext, sensorMgdl: null, meterMgdl: 154.0, readings: 72);

        var result = await _service.GetGriTimelineAsync(2025);

        result.Periods.Should().ContainSingle()
            .Which.Should().Match<GriTimelinePeriod>(p => p.AverageGlucoseMgdl == 154.0 && p.ReadingCount == 72);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAvailableYearsAsync_OneTableFails_KeepsTheYearsAndSourcesOfTheRest()
    {
        await using var seed = UseSqlite(new FailedReads(nameof(MeterGlucoseEntity)));
        await SeedGlucoseAsync(seed, sensorMgdl: 154.0, meterMgdl: 400.0);
        seed.Notes.Add(new NoteEntity { Id = Guid.NewGuid(), Timestamp = new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc), DataSource = "app" });
        await seed.SaveChangesAsync();

        var result = await _service.GetAvailableYearsAsync();

        result.Years.Should().StartWith([2024, 2025]);
        result.AvailableDataSources.Should().Equal("app", "dexcom");
        _readerLogger.Warnings.Should().HaveCount(2);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("years")]
    [InlineData("daily")]
    [InlineData("gri")]
    public async Task RequestCancelledDuringARead_ReadsNothingMoreAndDoesNotWarn(string method)
    {
        using var cts = new CancellationTokenSource();
        var reads = new CancelsDuringTheFirstRead(cts);
        await using var _ = UseSqlite(reads);

        Func<Task> call = method switch
        {
            "years" => () => _service.GetAvailableYearsAsync(cts.Token),
            "daily" => () => _service.GetDailySummaryAsync(2025, cancellationToken: cts.Token),
            _ => () => _service.GetGriTimelineAsync(2025, cancellationToken: cts.Token),
        };

        await call.Should().ThrowAsync<OperationCanceledException>();
        reads.Count.Should().Be(1);
        _logger.Warnings.Should().BeEmpty();
        _readerLogger.Warnings.Should().BeEmpty();
    }

    /// <summary>Seeds <paramref name="readings"/> hourly readings per non-null source.</summary>
    private static async Task SeedGlucoseAsync(
        NocturneDbContext seed, double? sensorMgdl, double? meterMgdl, int readings = 30)
    {
        var start = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < readings; i++)
        {
            if (sensorMgdl is { } sensor)
            {
                seed.SensorGlucose.Add(new SensorGlucoseEntity
                {
                    Id = Guid.NewGuid(),
                    Timestamp = start.AddHours(i),
                    Mgdl = sensor,
                    DataSource = "dexcom"
                });
            }
            if (meterMgdl is { } meter)
            {
                seed.MeterGlucose.Add(new MeterGlucoseEntity
                {
                    Id = Guid.NewGuid(),
                    Timestamp = start.AddHours(i),
                    Mgdl = meter,
                    DataSource = "meter"
                });
            }
        }
        await seed.SaveChangesAsync();
    }

    private void VerifyTimelineNeverCached() =>
        _distributed.Verify(
            c => c.SetAsync(
                It.IsAny<string>(),
                It.IsAny<EHbA1cTimelineResponse>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);

    /// <summary>Times out every read of the table <paramref name="entity"/> maps to.</summary>
    private sealed class FailedReads(string entity) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var table = eventData.Context!.Model.GetEntityTypes().Single(t => t.ClrType.Name == entity).GetTableName();
            return command.CommandText.Contains($"FROM \"{table}\"", StringComparison.Ordinal)
                ? throw new TimeoutException("simulated query timeout")
                : ValueTask.FromResult(result);
        }
    }

    /// <summary>Counts the reads that start, and cancels the request as the first one does.</summary>
    private sealed class CancelsDuringTheFirstRead(CancellationTokenSource request) : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            await request.CancelAsync();
            return result;
        }
    }

    #endregion
}
