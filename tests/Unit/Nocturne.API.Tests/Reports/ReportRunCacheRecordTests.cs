using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// The run cache takes the insulin and carb records of a range inside one it has read from that read, as a read of the
/// range alone returns them, and reads the target range schedule in force once, both for the one reader it serves.
/// </summary>
public class ReportRunCacheRecordTests
{
    private static readonly DateTimeOffset Now = RecordDatasetTests.Now;

    private sealed class Stores
    {
        public readonly Mock<IBolusRepository> Boluses = new();
        public readonly Mock<ICarbIntakeRepository> Carbs = new();
        public readonly Mock<ITempBasalRepository> Temps = new();
        public readonly Mock<IBasalInjectionRepository> Injections = new();

        /// <summary>Records every 50 minutes over 20 days, each kind offset from the others, and some on the ranges' edges.</summary>
        public Stores()
        {
            var start = Now.AddDays(-20).UtcDateTime;
            var times = Enumerable.Range(0, 20 * 29).Select(i => start.AddMinutes(50 * i))
                .Append(Now.AddDays(-5).UtcDateTime).Append(Now.AddDays(-2).UtcDateTime).ToList();
            var boluses = times.Select((t, i) => new Bolus
            {
                Id = Guid.NewGuid(), Timestamp = t, Insulin = 1 + i % 4, Kind = i % 2 == 0 ? BolusKind.Manual : BolusKind.Algorithm,
            }).ToList();
            var carbs = times.Select((t, i) => new CarbIntake { Id = Guid.NewGuid(), Timestamp = t.AddMinutes(10), Carbs = 5 + i % 9 }).ToList();
            var temps = times.Select((t, i) => new TempBasal
            {
                Id = Guid.NewGuid(), StartTimestamp = t.AddMinutes(-20), EndTimestamp = t.AddMinutes(10), Rate = 0.2 * (i % 5),
            }).ToList();
            var injections = times.Where((_, i) => i % 29 == 0)
                .Select(t => new BasalInjection { Id = Guid.NewGuid(), Timestamp = t, Units = 12 }).ToList();

            Boluses.Setup(b => b.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, BolusKind? kind, DateTime? _, Guid? _, CancellationToken _) =>
                    boluses.Where(b => b.Timestamp >= from && b.Timestamp <= to && b.Kind == kind).ToList());
            Carbs.Setup(c => c.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, DateTime? _, Guid? _, CancellationToken _) =>
                    carbs.Where(c => c.Timestamp >= from && c.Timestamp <= to).ToList());
            Temps.Setup(t => t.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                    temps.Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to).ToList());
            Injections.Setup(i => i.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                    injections.Where(i => i.Timestamp >= from && i.Timestamp <= to).ToList());
        }

        public IServiceProvider Reader() => new ServiceCollection()
            .AddSingleton(Boluses.Object).AddSingleton(Carbs.Object).AddSingleton(Temps.Object).AddSingleton(Injections.Object)
            .AddSingleton<Core.Contracts.Analytics.IStatisticsService>(new StatisticsService(new RecordDatasetTests.FixedTime(Now)))
            .AddSingleton<TimeProvider>(new RecordDatasetTests.FixedTime(Now))
            .AddAnalyticsReaders()
            .BuildServiceProvider();

        public int Reads => Boluses.Invocations.Count + Carbs.Invocations.Count + Temps.Invocations.Count + Injections.Invocations.Count;
    }

    private static ReportDatasetRequest Request(IServiceProvider services, DateTimeOffset from, DateTimeOffset to, ReportRunCache? cache, ReportReadLog? log = null) =>
        new(new GlucoseStatisticsParameters(), ReportPanelKind.StatTiles, from, to, false, new HashSet<string> { Scope.GlucoseRead, Scope.TreatmentsRead },
            services, log ?? new ReportReadLog(), RunCache: cache, Now: Now);

    public static TheoryData<string, double, double> Inside => new()
    {
        { "the whole read", 14, 0 },
        { "edges on records", 5, 2 },
        { "edges between records", 9.013, 3.7 },
        { "one day", 7, 6 },
    };

    [Theory]
    [MemberData(nameof(Inside))]
    public async Task The_records_of_a_range_inside_a_read_are_those_a_read_of_the_range_alone_returns(string range, double fromDays, double toDays)
    {
        var stores = new Stores();
        var reader = stores.Reader();
        var cache = new ReportRunCache();
        var log = new ReportReadLog();
        var from = Now.AddDays(-fromDays);
        var to = Now.AddDays(-toDays);

        await cache.InsulinAsync(Request(reader, Now.AddDays(-14), Now, cache, log), CancellationToken.None);
        var slice = await cache.InsulinAsync(Request(reader, from, to, cache, log), CancellationToken.None);
        stores.Reads.Should().Be(5, $"{range} is taken from the read that holds it");
        var alone = await new ReportRunCache().InsulinAsync(Request(reader, from, to, null), CancellationToken.None);

        JsonSerializer.Serialize(slice).Should().Be(JsonSerializer.Serialize(alone), $"the records of {range} are those of its own read");
        slice.Insulin.TempBasals.Should().Contain(t => t.StartTimestamp < from.UtcDateTime, "a temp basal begun before the range can still run in it");
        log.Datasets.Should().Equal("treatments");
        var wide = await new ReportRunCache().InsulinAsync(Request(reader, Now.AddDays(-14), Now, null), CancellationToken.None);
        log.RecordCount.Should().Be(wide.Count, "the wide read is counted once, and the range taken from it is not counted again");
    }

    [Fact]
    public async Task Records_are_refused_to_another_reader_and_a_wider_read_replaces_a_narrower_one()
    {
        var stores = new Stores();
        var owner = stores.Reader();
        var cache = new ReportRunCache();

        await cache.InsulinAsync(Request(owner, Now.AddDays(-2), Now, cache), CancellationToken.None);
        var other = () => cache.InsulinAsync(Request(stores.Reader(), Now.AddDays(-2), Now, cache), CancellationToken.None);
        await other.Should().ThrowAsync<InvalidOperationException>("another reader's services carry its own tenant and clamp");
        stores.Reads.Should().Be(5);

        await cache.InsulinAsync(Request(owner, Now.AddDays(-14), Now, cache), CancellationToken.None);
        await cache.InsulinAsync(Request(owner, Now.AddDays(-2), Now, cache), CancellationToken.None);
        await cache.InsulinAsync(Request(owner, Now.AddDays(-13), Now.AddDays(-12), cache), CancellationToken.None);
        stores.Reads.Should().Be(10, "every range after the wide read is taken from it");
    }

    [Fact]
    public async Task Glucose_statistics_insulin_figures_of_a_range_inside_a_read_equal_those_of_the_range_read_alone()
    {
        var stores = new Stores();
        var services = new ServiceCollection()
            .AddSingleton(stores.Boluses.Object).AddSingleton(stores.Carbs.Object).AddSingleton(stores.Temps.Object).AddSingleton(stores.Injections.Object)
            .AddSingleton<Core.Contracts.Analytics.IStatisticsService>(new StatisticsService(new RecordDatasetTests.FixedTime(Now)))
            .AddSingleton<TimeProvider>(new RecordDatasetTests.FixedTime(Now))
            .AddAnalyticsReaders()
            .BuildServiceProvider();
        var cache = new ReportRunCache();

        await GlucoseStatisticsDataset.InsulinAsync(Request(services, Now.AddDays(-14), Now, cache), CancellationToken.None);
        var slice = await GlucoseStatisticsDataset.InsulinAsync(Request(services, Now.AddDays(-9), Now.AddDays(-2), cache), CancellationToken.None);
        var alone = await GlucoseStatisticsDataset.InsulinAsync(Request(services, Now.AddDays(-9), Now.AddDays(-2), null), CancellationToken.None);

        slice.Should().NotBeNull();
        JsonSerializer.Serialize(slice).Should().Be(JsonSerializer.Serialize(alone));
        stores.Reads.Should().Be(10, "the wide read and the read alone; the slice reads nothing");
    }

    [Fact]
    public async Task The_schedule_in_force_is_read_once_and_refused_to_another_reader()
    {
        var cache = new ReportRunCache();
        var first = new ServiceCollection().BuildServiceProvider();
        var second = new ServiceCollection().BuildServiceProvider();
        var reads = 0;
        Task<TargetRangeSchedule?> Read()
        {
            reads++;
            return Task.FromResult<TargetRangeSchedule?>(new TargetRangeSchedule { ProfileName = $"read {reads}" });
        }

        var a = await cache.ScheduleAsync(Request(first, Now.AddDays(-14), Now, cache), Read);
        var b = await cache.ScheduleAsync(Request(first, Now.AddDays(-2), Now, cache), Read);
        var c = () => cache.ScheduleAsync(Request(second, Now.AddDays(-2), Now, cache), Read);

        b.Should().BeSameAs(a, "the schedule active now is the same for every range");
        await c.Should().ThrowAsync<InvalidOperationException>();
        reads.Should().Be(1);
    }
}
