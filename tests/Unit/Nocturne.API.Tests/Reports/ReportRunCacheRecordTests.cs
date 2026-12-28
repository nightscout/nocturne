using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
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
        public readonly Mock<IBasalSegmentService> Schedule = MockBasalSegments.None();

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
            .AddSingleton(Schedule.Object)
            .AddSingleton<Core.Contracts.Analytics.IStatisticsService>(new StatisticsService(new RecordDatasetTests.FixedTime(Now)))
            .AddSingleton<TimeProvider>(new RecordDatasetTests.FixedTime(Now))
            .AddAnalyticsReaders()
            .BuildServiceProvider();

        /// <summary>A basal schedule of 1 U/h over whatever window it is asked for.</summary>
        public Stores WithBasalSchedule()
        {
            Schedule.Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Returns((long from, long to, CancellationToken _) => new[] { new BasalSegment(from, to, 1.0, 1.0, "Default") }.ToAsyncEnumerable());
            return this;
        }

        /// <summary>No basal injection in any window, so the basal schedule counts.</summary>
        public Stores WithoutInjections()
        {
            Injections.Setup(i => i.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            return this;
        }

        public int ScheduleReads => Schedule.Invocations.Count;

        public int Reads => Boluses.Invocations.Count + Carbs.Invocations.Count + Temps.Invocations.Count + Injections.Invocations.Count;
    }

    private static ReportDatasetRequest Request(
        IServiceProvider services, DateTimeOffset from, DateTimeOffset to, ReportRunCache? cache, ReportReadLog? log = null, bool therapy = false) =>
        new(new GlucoseStatisticsParameters(), ReportPanelKind.StatTiles, from, to, false,
            new HashSet<string>(therapy ? [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead] : [Scope.GlucoseRead, Scope.TreatmentsRead]),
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
    public async Task The_schedule_in_force_is_read_once_per_end_and_refused_to_another_reader()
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
        var earlier = await cache.ScheduleAsync(Request(first, Now.AddDays(-14), Now.AddDays(-7), cache), Read);
        var c = () => cache.ScheduleAsync(Request(second, Now.AddDays(-2), Now, cache), Read);

        b.Should().BeSameAs(a, "ranges that end together are scored against one schedule");
        earlier.Should().NotBeSameAs(a, "a range that ends earlier reads the schedule in force then");
        await c.Should().ThrowAsync<InvalidOperationException>();
        reads.Should().Be(2);
    }

    [Fact]
    public async Task The_insulin_figures_of_a_range_are_computed_once_and_refused_to_another_reader()
    {
        var stores = new Stores();
        var owner = stores.Reader();
        var cache = new ReportRunCache();

        var first = await cache.InsulinFiguresAsync(Request(owner, Now.AddDays(-14), Now, cache), CancellationToken.None);
        var reads = stores.Reads;
        var again = await cache.InsulinFiguresAsync(Request(owner, Now.AddDays(-14), Now, cache), CancellationToken.None);
        var other = () => cache.InsulinFiguresAsync(Request(stores.Reader(), Now.AddDays(-14), Now, cache), CancellationToken.None);

        first.Should().NotBeNull();
        again.Should().BeSameAs(first);
        stores.Reads.Should().Be(reads, "the second ask reads and computes nothing");
        await other.Should().ThrowAsync<InvalidOperationException>("the figures held belong to the reader that read them");
    }

    [Fact]
    public async Task The_insulin_figures_of_a_range_with_no_record_are_none()
    {
        var stores = new Stores();
        var cache = new ReportRunCache();

        var figures = await cache.InsulinFiguresAsync(Request(stores.Reader(), Now.AddDays(-60), Now.AddDays(-50), cache), CancellationToken.None);

        figures.Should().BeNull();
    }

    [Fact]
    public async Task Without_therapy_read_the_insulin_figures_read_no_schedule_and_say_the_basal_is_not_exact()
    {
        var stores = new Stores().WithBasalSchedule().WithoutInjections();
        var cache = new ReportRunCache();

        var figures = await cache.InsulinFiguresAsync(Request(stores.Reader(), Now.AddDays(-14), Now, cache), CancellationToken.None);

        figures!.IsBasalEstimated.Should().BeTrue();
        stores.ScheduleReads.Should().Be(0);
    }

    [Fact]
    public async Task With_therapy_read_every_range_inside_a_read_of_the_schedule_takes_it_from_that_read()
    {
        var stores = new Stores().WithBasalSchedule().WithoutInjections();
        var reader = stores.Reader();
        var cache = new ReportRunCache();
        var log = new ReportReadLog();

        await cache.BasalScheduleAsync(Request(reader, Now.AddDays(-14), Now, cache, log, therapy: true), CancellationToken.None);
        var inside = await cache.InsulinFiguresAsync(Request(reader, Now.AddDays(-9), Now.AddDays(-2), cache, log, therapy: true), CancellationToken.None);

        inside!.IsBasalEstimated.Should().BeFalse("a schedule of 1 U/h covers the range");
        stores.ScheduleReads.Should().Be(1);
        log.Datasets.Should().Contain("profiles");
    }

    private static long Mills(DateTimeOffset at) => at.ToUnixTimeMilliseconds();

    public static TheoryData<string, double, double> ReadsTheWideReadCovers => new()
    {
        { "strictly inside", 13, 11 },
        { "from the same start", 14, 12 },
        { "to the same end", 2, 0 },
    };

    [Theory]
    [MemberData(nameof(ReadsTheWideReadCovers))]
    public async Task A_wider_read_of_the_schedule_replaces_the_narrower_reads_it_covers(string covered, double fromDays, double toDays)
    {
        var stores = new Stores().WithBasalSchedule();
        var reader = stores.Reader();
        var cache = new ReportRunCache();
        var (from, to) = (Now.AddDays(-fromDays), Now.AddDays(-toDays));

        await cache.BasalScheduleAsync(Request(reader, from, to, cache, therapy: true), CancellationToken.None);
        await cache.BasalScheduleAsync(Request(reader, Now.AddDays(-14), Now, cache, therapy: true), CancellationToken.None);
        var again = await cache.BasalScheduleAsync(Request(reader, from, to, cache, therapy: true), CancellationToken.None);

        (again.Segments.Single().StartMills, again.Segments.Single().EndMills).Should().Be((Mills(Now.AddDays(-14)), Mills(Now)), $"the narrower read ({covered}) is replaced by the wide one");
        stores.ScheduleReads.Should().Be(2);
    }

    [Fact]
    public async Task A_read_of_the_schedule_keeps_a_read_the_new_one_does_not_cover()
    {
        var stores = new Stores().WithBasalSchedule();
        var reader = stores.Reader();
        var cache = new ReportRunCache();

        await cache.BasalScheduleAsync(Request(reader, Now.AddDays(-2), Now.AddDays(-1), cache, therapy: true), CancellationToken.None);
        await cache.BasalScheduleAsync(Request(reader, Now.AddDays(-14), Now.AddDays(-13), cache, therapy: true), CancellationToken.None);
        await cache.BasalScheduleAsync(Request(reader, Now.AddDays(-2), Now.AddDays(-1), cache, therapy: true), CancellationToken.None);

        stores.ScheduleReads.Should().Be(2, "the read of the later days is kept, and taken from again");
    }

    [Fact]
    public async Task A_range_that_only_overlaps_a_read_of_the_schedule_is_read_in_full()
    {
        var stores = new Stores().WithBasalSchedule();
        var reader = stores.Reader();
        var cache = new ReportRunCache();

        await cache.BasalScheduleAsync(Request(reader, Now.AddDays(-4), Now.AddDays(-2), cache, therapy: true), CancellationToken.None);
        var across = await cache.BasalScheduleAsync(Request(reader, Now.AddDays(-3), Now.AddDays(-1), cache, therapy: true), CancellationToken.None);

        across.Segments.Single().StartMills.Should().Be(Mills(Now.AddDays(-3)));
        stores.ScheduleReads.Should().Be(2);
    }
}
