using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// The run cache takes the readings of a range inside one it has read from that read: the rows and the glucose
/// statistics are those of a read of the range alone, the database is read once and the audit records it once, and a
/// range is taken only from a read the same reader made.
/// </summary>
public class ReportRunCacheTests
{
    private static readonly DateTimeOffset Now = RecordDatasetTests.Now;

    private static readonly DateTimeOffset WideFrom = Now.AddDays(-14);

    /// <summary>
    /// Every five minutes over fifteen days before <see cref="Now"/>, values spread over every band, with gaps that
    /// straddle and end at the edges the ranges below take, and two readings at one instant on an edge.
    /// </summary>
    private static List<SensorGlucose> Readings()
    {
        bool InGap(DateTimeOffset at) =>
            (at > Now.AddDays(-10).AddHours(-2) && at < Now.AddDays(-10).AddHours(1))
            || (at >= Now.AddDays(-3).AddHours(-4) && at < Now.AddDays(-3))
            || (at > Now.AddDays(-7).AddHours(-6) && at < Now.AddDays(-7).AddHours(6));

        var readings = Enumerable.Range(0, 15 * 288)
            .Select(i => (At: Now.AddMinutes(-5.0 * i), Index: i))
            .Where(r => !InGap(r.At))
            .Select(r => new SensorGlucose { Id = Guid.NewGuid(), Timestamp = r.At.UtcDateTime, Mgdl = 40 + r.Index * 37 % 330 })
            .ToList();
        readings.Add(new SensorGlucose { Id = Guid.NewGuid(), Timestamp = Now.AddDays(-5).UtcDateTime, Mgdl = 61 });
        return readings;
    }

    /// <summary>
    /// <see cref="ISensorGlucoseRepository.GetForAnalyticsAsync"/> over <paramref name="readings"/> as the repository
    /// reads: bounds inclusive and truncated to the microsecond as Npgsql sends them, in timestamp then id order, at
    /// most the limit, after the cursor when one is given.
    /// </summary>
    private static Mock<ISensorGlucoseRepository> Store(Mock<ISensorGlucoseRepository> glucose, IReadOnlyList<SensorGlucose> readings)
    {
        var ordered = readings.OrderBy(r => r.Timestamp).ThenBy(r => r.Id).ToList();
        glucose.Setup(g => g.GetForAnalyticsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int offset, bool _, DateTime? afterAt, Guid? afterId,
                CancellationToken _, Guid? _, GlucoseStreams _) =>
            {
                var rows = ordered.Where(r => r.Timestamp >= Microseconds(from!.Value) && r.Timestamp <= Microseconds(to!.Value));
                rows = afterAt is { } at && afterId is { } id
                    ? rows.Where(r => r.Timestamp > at || (r.Timestamp == at && r.Id.CompareTo(id) > 0))
                    : rows.Skip(offset);
                return rows.Take(limit).ToList();
            });
        return glucose;
    }

    private static DateTime Microseconds(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMicrosecond, at.Kind);

    private static ReportDatasetRequest Request(
        IServiceProvider services, DateTimeOffset from, DateTimeOffset to, ReportRunCache? cache, ReportReadLog? log = null,
        IReadOnlyList<string>? fields = null, params string[] scopes) =>
        new(new GlucoseStatisticsParameters(), ReportPanelKind.StatTiles, from, to, false,
            new HashSet<string>(scopes.Length > 0 ? scopes : [Scope.GlucoseRead]), services, log ?? new ReportReadLog(), RunCache: cache,
            Now: Now, Zone: TimeZoneInfo.Utc, Fields: fields);

    private static int Reads(Mock<ISensorGlucoseRepository> glucose) =>
        glucose.Invocations.Count(i => i.Method.Name == nameof(ISensorGlucoseRepository.GetForAnalyticsAsync));

    /// <summary>Ranges inside [<see cref="WideFrom"/>, <see cref="Now"/>], by days before <see cref="Now"/> and ticks past it.</summary>
    public static TheoryData<string, double, long, double, long> Inside => new()
    {
        { "the whole read", 14, 0, 0, 0 },
        { "from the read's start", 14, 0, 10, 0 },
        { "to the read's end", 3, 0, 0, 0 },
        { "inside, edges between readings", 9.0017, 0, 2.0001, 0 },
        { "edges on readings, one with two readings at its instant", 5, 0, 4, 0 },
        { "edges in gaps", 10.05, 0, 7.1, 0 },
        { "inside a gap", 7.2, 0, 6.9, 0 },
        { "edges a few ticks off a reading", 6, 7, 5, -3 },
    };

    /// <summary>The ranges of <see cref="Inside"/>, and one instant, which has rows but no width to take statistics over.</summary>
    public static TheoryData<string, double, long, double, long> InsideAndOneInstant
    {
        get
        {
            var ranges = Inside;
            ranges.Add("one instant", 5, 0, 5, 0);
            return ranges;
        }
    }

    [Theory]
    [MemberData(nameof(InsideAndOneInstant))]
    public async Task The_readings_of_a_range_inside_a_read_are_those_a_read_of_the_range_alone_returns(
        string range, double fromDays, long fromTicks, double toDays, long toTicks)
    {
        var glucose = Store(new Mock<ISensorGlucoseRepository>(), Readings());
        var services = new ServiceCollection().AddSingleton(PatientRecords.Judging(TargetGroups.Default)).AddSingleton(glucose.Object).BuildServiceProvider();
        var cache = new ReportRunCache();
        var from = Now.AddDays(-fromDays).AddTicks(fromTicks);
        var to = Now.AddDays(-toDays).AddTicks(toTicks);

        await cache.GlucoseAsync(Request(services, WideFrom, Now, cache), CancellationToken.None);
        var slice = await cache.GlucoseAsync(Request(services, from, to, cache), CancellationToken.None);
        var alone = await new ReportRunCache().GlucoseAsync(Request(services, from, to, null), CancellationToken.None);

        slice.Should().Equal(alone, $"the rows of {range} are the rows its own read returns, in its order");
        Reads(glucose).Should().Be(2, "the range inside the read is not read again; only the read of it alone is");
    }

    [Theory]
    [MemberData(nameof(Inside))]
    public async Task Glucose_statistics_of_a_range_inside_a_read_equal_those_of_the_range_read_alone(
        string range, double fromDays, long fromTicks, double toDays, long toTicks)
    {
        var harness = new RecordDatasetTests.Harness();
        Store(harness.Glucose, Readings());
        harness.WithTargetRange(("00:00", 80, 160), ("08:00", 90, 180));
        var services = harness.Arrange(Scope.GlucoseRead, Scope.TherapyRead).Context.Services;
        var from = Now.AddDays(-fromDays).AddTicks(fromTicks);
        var to = Now.AddDays(-toDays).AddTicks(toTicks);
        var dataset = new GlucoseStatisticsDataset();

        foreach (var fields in new IReadOnlyList<string>?[] { null, GlucoseStatisticsDataset.OwnRangeFields })
        {
            var cache = new ReportRunCache();
            await dataset.RunAsync(Request(services, WideFrom, Now, cache, fields: fields, scopes: [Scope.GlucoseRead, Scope.TherapyRead]),
                CancellationToken.None);
            var reads = harness.GlucoseReads;
            var slice = await dataset.RunAsync(Request(services, from, to, cache, fields: fields, scopes: [Scope.GlucoseRead, Scope.TherapyRead]),
                CancellationToken.None);
            harness.GlucoseReads.Should().Be(reads, $"{range} is taken from the read that holds it");
            var alone = await dataset.RunAsync(Request(services, from, to, null, fields: fields, scopes: [Scope.GlucoseRead, Scope.TherapyRead]),
                CancellationToken.None);

            JsonSerializer.Serialize(slice).Should().Be(JsonSerializer.Serialize(alone),
                $"the statistics of {range}{(fields is null ? "" : " with the own-range fields")} are those of its own read");
            if (fields is not null && slice.Rows[0]["readings"] is > 0)
                slice.Rows[0]["timeInOwnRange"].Should().NotBeNull("the own-range fields are computed on the slice");
        }
    }

    [Fact]
    public async Task A_run_that_reads_a_range_and_then_one_inside_it_reads_the_database_once_and_audits_it_once()
    {
        var harness = new RecordDatasetTests.Harness();
        var readings = Readings();
        Store(harness.Glucose, readings);
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        var result = await runner.RunAsync(RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "panels": [
              { "id": "fortnight", "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "range": { "hours": 336 } },
              { "id": "two-days", "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "range": { "hours": 48 } },
              { "id": "day", "kind": "chart", "range": { "hours": 24 }, "tracks": [ { "layers": [ { "dataset": { "name": "glucose_distribution" } } ] } ] } ] }
            """).RootElement).Spec!, context, CancellationToken.None);

        result.Panels.Should().OnlyContain(p => p.Status == ReportPanelStatus.Ok);
        harness.GlucoseReads.Should().Be(1);
        readLog.Datasets.Should().Equal("glucose", "target_group");
        readLog.RecordCount.Should().Be(readings.Count(r => r.Timestamp >= WideFrom.UtcDateTime && r.Timestamp <= Now.UtcDateTime),
            "the fortnight's readings, counted once for the read and not again for the ranges taken from it");
    }

    [Fact]
    public async Task A_history_clamped_run_reads_the_last_day_once_and_takes_the_shorter_range_from_it()
    {
        var harness = new RecordDatasetTests.Harness();
        Store(harness.Glucose, Readings());
        var (runner, context, _) = harness.ArrangeClamped(Scope.GlucoseRead);

        await runner.RunAsync(RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "panels": [
              { "id": "fortnight", "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "range": { "hours": 336 } },
              { "id": "hours", "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "range": { "hours": 6 } } ] }
            """).RootElement).Spec!, context, CancellationToken.None);

        harness.Glucose.Verify(g => g.GetForAnalyticsAsync(Now.AddHours(-24).UtcDateTime, Now.UtcDateTime, null, null, It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()),
            Times.Once, "the wider read is clamped to the last day as a read of the range alone is");
        harness.GlucoseReads.Should().Be(1);
    }

    [Fact]
    public async Task A_cache_serves_the_reader_of_its_first_request_and_refuses_another()
    {
        var harness = new RecordDatasetTests.Harness();
        Store(harness.Glucose, Readings());
        var owner = harness.Arrange(Scope.GlucoseRead).Context.Services;
        var other = harness.Arrange(Scope.GlucoseRead).Context.Services;
        var cache = new ReportRunCache();
        await cache.GlucoseAsync(Request(owner, WideFrom, Now, cache), CancellationToken.None);

        var asOther = Request(other, Now.AddDays(-2), Now, cache);
        foreach (var read in new Func<Task>[]
        {
            () => cache.GlucoseAsync(asOther, CancellationToken.None),
            () => cache.AnalysisAsync(asOther, CancellationToken.None),
            () => cache.ClockAsync(asOther, CancellationToken.None),
            () => cache.ChartAsync(asOther, CancellationToken.None),
        })
        {
            await read.Should().ThrowAsync<InvalidOperationException>(
                "no key names the reader, so another reader's request would be answered with the first reader's rows");
        }
        harness.GlucoseReads.Should().Be(1);
        (await cache.AnalysisAsync(Request(owner, Now.AddDays(-2), Now, cache), CancellationToken.None)).BasicStats.Count
            .Should().BeGreaterThan(0, "the first reader is still served");
    }

    [Fact]
    public async Task A_run_reads_the_target_group_once_and_audits_it_and_a_standard_ranges_read_does_not_need_it()
    {
        var harness = new RecordDatasetTests.Harness();
        Store(harness.Glucose, Readings());
        harness.JudgedAs(DiabetesPopulation.PregnancyType1);
        var services = harness.Arrange(Scope.GlucoseRead).Context.Services;
        var cache = new ReportRunCache();
        var log = new ReportReadLog();
        var standard = new ReportRunCache();
        var standardLog = new ReportReadLog();

        var wide = await cache.AnalysisAsync(Request(services, WideFrom, Now, cache, log), CancellationToken.None);
        await cache.AnalysisAsync(Request(services, Now.AddDays(-2), Now, cache, log), CancellationToken.None);
        var fixedRanges = await standard.AnalysisAsync(
            Request(services, WideFrom, Now, standard, standardLog) with { Parameters = new GlucoseStatisticsParameters { StandardRanges = true } },
            CancellationToken.None);

        harness.Records.Verify(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>()), Times.Once);
        log.Datasets.Should().Equal(ReportReadCategory.TargetGroup, "glucose");
        standardLog.Datasets.Should().Equal("glucose");
        (wide.TimeInRange.Thresholds!.TargetBottom, wide.TimeInRange.Thresholds.TargetTop).Should().Be((63, 140));
        (fixedRanges.TimeInRange.Thresholds!.TargetBottom, fixedRanges.TimeInRange.Thresholds.TargetTop).Should().Be((70, 180));
    }

    [Fact]
    public async Task A_read_that_holds_earlier_ones_answers_their_ranges_after_them()
    {
        var glucose = Store(new Mock<ISensorGlucoseRepository>(), Readings());
        var services = new ServiceCollection().AddSingleton(PatientRecords.Judging(TargetGroups.Default)).AddSingleton(glucose.Object).BuildServiceProvider();
        var cache = new ReportRunCache();
        var log = new ReportReadLog();

        var first = await cache.GlucoseAsync(Request(services, Now.AddDays(-2), Now, cache, log), CancellationToken.None);
        await cache.GlucoseAsync(Request(services, WideFrom, Now, cache, log), CancellationToken.None);
        var again = await cache.GlucoseAsync(Request(services, Now.AddDays(-2), Now, cache, log), CancellationToken.None);
        await cache.GlucoseAsync(Request(services, Now.AddDays(-13), Now.AddDays(-12), cache, log), CancellationToken.None);

        again.Should().Equal(first);
        Reads(glucose).Should().Be(2, "the narrow range was read before the wide one; every range after is taken from the wide read");
        log.Datasets.Should().Equal("glucose");
    }

    [Fact]
    public async Task A_range_longer_than_one_read_may_cover_is_read_in_spans_and_pages_within_the_limits()
    {
        var start = Now.AddDays(-200);
        var minutely = Enumerable.Range(0, 60 * 1440)
            .Select(i => new SensorGlucose { Id = Guid.NewGuid(), Timestamp = start.AddMinutes(i).UtcDateTime, Mgdl = 100 + i % 50 })
            .ToList();
        var boundary = start.UtcDateTime + ReportRunCache.MaxGlucoseReadSpan;
        var atBoundary = Enumerable.Range(0, 3).Select(i => new SensorGlucose { Id = Guid.NewGuid(), Timestamp = boundary, Mgdl = 80 + i });
        var fiveMinutely = Enumerable.Range(0, 120 * 288)
            .Select(i => new SensorGlucose { Id = Guid.NewGuid(), Timestamp = start.AddDays(60).AddMinutes(5.0 * i).UtcDateTime, Mgdl = 150 });
        List<SensorGlucose> readings = [.. minutely, .. atBoundary, .. fiveMinutely];
        var glucose = Store(new Mock<ISensorGlucoseRepository>(), readings);
        var services = new ServiceCollection().AddSingleton(PatientRecords.Judging(TargetGroups.Default)).AddSingleton(glucose.Object).BuildServiceProvider();
        var log = new ReportReadLog();

        var rows = await new ReportRunCache().GlucoseAsync(Request(services, start, Now, null, log), CancellationToken.None);

        rows.Should().Equal(readings.Where(r => r.Timestamp <= Now.UtcDateTime).OrderBy(r => r.Timestamp).ThenBy(r => r.Id),
            "every reading once, in order, across the spans and pages it was read in");
        var calls = glucose.Invocations.Where(i => i.Method.Name == nameof(ISensorGlucoseRepository.GetForAnalyticsAsync)).ToList();
        calls.Should().OnlyContain(c => (DateTime)c.Arguments[1]! - (DateTime)c.Arguments[0]! <= ReportRunCache.MaxGlucoseReadSpan);
        calls.Should().OnlyContain(c => (int)c.Arguments[4]! == ReportDatasetRequest.MaxWholeRows);
        var resumed = calls.Where(c => c.Arguments[7] is DateTime).ToList();
        resumed.Should().OnlyContain(c => (DateTime)c.Arguments[0]! >= (DateTime)c.Arguments[7]!,
            "a page after the first starts its window no earlier than the row it resumes after");
        resumed.Should().Contain(c => (DateTime)c.Arguments[0]! == (DateTime)c.Arguments[7]!,
            "a page inside a span starts its window at the row it resumes after, not at the span's start");
        calls.Should().HaveCountGreaterThan(3, "200 days is three spans, and the first holds more readings than one page");
        log.RecordCount.Should().Be(rows.Count);
    }
}
