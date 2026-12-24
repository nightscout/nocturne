using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// A sync that a person starts above the resume point moves that point past what it left out, so the crawl
/// records the stretch and the scheduled syncs read it.
/// </summary>
public class SkippedHistoryCrawlTests
{
    public class TestConfig : BaseConnectorConfiguration;

    private const string Mark = "Glucose";
    private const string GapFrom = "Glucose.GapFrom";
    private const string GapTo = "Glucose.GapTo";

    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(5);

    private readonly InMemoryConnectorStateStore _state = new();
    private readonly StoringConnectorPublisher _store;
    private readonly CrawlProbe _probe;

    public SkippedHistoryCrawlTests()
    {
        _store = new StoringConnectorPublisher(_state);
        _probe = new CrawlProbe(_store);
    }

    private static DateTime May(int day) => new(2026, 5, day, 0, 0, 0, DateTimeKind.Utc);

    private DateTime[] Days => [.. _store.Stored.Values.OfType<SensorGlucose>().Select(r => r.Timestamp).Order()];

    /// <summary>One reading a day, on the days of May given.</summary>
    private static DateTime[] Daily(int first, int last) => [.. Enumerable.Range(first, last - first + 1).Select(May)];

    private async Task<SyncResult> RunAsync(DateTime? from = null, DateTime? to = null)
    {
        _probe.Requested.Clear();
        _store.Watermark = Days is [.., var newest] ? newest : null;
        return await _probe.SyncDataAsync(new SyncRequest { From = from, To = to }, new TestConfig(), CancellationToken.None);
    }

    private async Task StoredUpToMayFirstAsync()
    {
        _probe.Source = [May(1)];
        await RunAsync();
        Days.Should().Equal(May(1));
        _probe.Source = Daily(1, 20);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(null)]
    public async Task A_sync_started_above_the_resume_point_stores_what_was_asked_and_the_next_scheduled_one_the_days_before_it(int? to)
    {
        await StoredUpToMayFirstAsync();

        var result = await RunAsync(May(15), to is { } day ? May(day) : null);

        Days.Should().Equal([May(1), .. Daily(15, 20)]);
        _probe.Requested.Should().OnlyContain(range => range.From == May(15));
        result.HistoryToCome.Should().Be(new HistoryStretch(May(1) - Overlap, May(15)));

        var next = await RunAsync();

        Days.Should().Equal(Daily(1, 20));
        next.HistoryToCome.Should().BeNull();
        _state.Resume.Should().NotContainKeys(Mark, GapFrom, GapTo);
    }

    [Fact]
    public async Task A_first_sync_of_a_range_leaves_the_older_history_to_the_scheduled_syncs()
    {
        _probe.Source = Daily(1, 20);

        var result = await RunAsync(May(15), May(20));

        Days.Should().Equal(Daily(15, 20));
        result.HistoryToCome.Should().Be(new HistoryStretch(null, May(15)));

        await RunAsync();

        Days.Should().Equal(Daily(1, 20));
        _state.Resume.Should().NotContainKeys(Mark, GapFrom, GapTo);
    }

    [Fact]
    public async Task A_first_sync_of_a_range_keeps_a_deeper_reach_of_the_history_already_owed()
    {
        _state.Resume[Mark] = May(18);
        _probe.Source = Daily(1, 20);

        await RunAsync(May(15), May(20));

        _state.Resume[Mark].Should().Be(May(18));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_sync_that_fails_owes_everything_from_the_resume_point_to_what_it_stored(int refusedPage)
    {
        await StoredUpToMayFirstAsync();
        _probe.RefusesPage = refusedPage;

        (await RunAsync(May(15), May(20))).Success.Should().BeFalse();

        _state.Resume[GapFrom].Should().Be(May(1) - Overlap);
        _state.Resume[GapTo].Should().BeOnOrAfter(May(15));

        _probe.RefusesPage = null;
        await RunAsync();

        Days.Should().Equal(Daily(1, 20));
    }

    [Fact]
    public async Task The_stretch_is_recorded_before_anything_of_the_run_is_stored()
    {
        await StoredUpToMayFirstAsync();
        DateTime? owedAtFirstRequest = null;
        _probe.OnRequest = () => owedAtFirstRequest ??= _state.Resume.TryGetValue(GapTo, out var to) ? to : null;

        await RunAsync(May(15), May(20));

        owedAtFirstRequest.Should().Be(May(15));
    }

    [Fact]
    public async Task A_second_stretch_joins_the_first_one_still_owed()
    {
        await StoredUpToMayFirstAsync();
        await RunAsync(May(5), May(8));

        var result = await RunAsync(May(15), May(20));

        result.HistoryToCome.Should().Be(new HistoryStretch(May(8) - Overlap, May(15)));
        (_state.Resume[GapFrom], _state.Resume[GapTo]).Should().Be((May(1) - Overlap, May(15)));

        await RunAsync();

        Days.Should().Equal(Daily(1, 20));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(14)]
    public async Task A_sync_that_starts_at_or_below_the_resume_point_owes_nothing(int minutesBelow)
    {
        await StoredUpToMayFirstAsync();

        var result = await RunAsync(May(1) - Overlap - TimeSpan.FromMinutes(minutesBelow - 1), May(20));

        result.HistoryToCome.Should().BeNull();
        _state.Resume.Should().NotContainKeys(Mark, GapFrom, GapTo);
        Days.Should().Equal(Daily(1, 20));
    }

    [Fact]
    public async Task A_sync_that_stored_nothing_says_nothing_of_later_syncs()
    {
        await StoredUpToMayFirstAsync();
        _probe.Source = Daily(1, 14);

        (await RunAsync(May(15), May(20))).HistoryToCome.Should().BeNull();
    }

    [Fact]
    public async Task A_sync_over_the_whole_stretch_closes_it_without_reading_it_twice()
    {
        await StoredUpToMayFirstAsync();
        await RunAsync(May(15), May(20));

        await RunAsync(May(1) - Overlap, May(15));

        _probe.Requested.Should().OnlyContain(range => range.From == May(1) - Overlap && range.To == May(15)).And.ContainSingle();
        _state.Resume.Should().NotContainKeys(GapFrom, GapTo);
    }

    [Fact]
    public async Task A_sync_that_ends_inside_the_stretch_leaves_it_owed()
    {
        await StoredUpToMayFirstAsync();
        await RunAsync(May(15), May(20));

        await RunAsync(May(1) - Overlap, May(10));

        _state.Resume[GapTo].Should().Be(May(15));
    }

    [Fact]
    public async Task A_sync_over_a_part_of_the_stretch_leaves_none_of_it_unread()
    {
        await StoredUpToMayFirstAsync();
        await RunAsync(May(15), May(20));

        await RunAsync(May(10), May(20));

        _probe.Requested.Should().Equal((May(10), May(20)));
        Days.Should().Equal([May(1), .. Daily(10, 20)]);

        await RunAsync();

        Days.Should().Equal(Daily(1, 20));
    }

    [Fact]
    public async Task A_second_range_after_a_first_sync_of_one_reads_none_of_the_older_history()
    {
        _probe.Source = Daily(1, 20);
        await RunAsync(May(15), May(20));

        await RunAsync(May(19), May(20));

        _probe.Requested.Should().Equal((May(19), May(20)));
        _state.Resume[Mark].Should().Be(May(15));
    }

    private sealed class CrawlProbe(StoringConnectorPublisher publisher)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            NullLogger<CrawlProbe>.Instance,
            new RecordingRetryDelayStrategy(),
            new FakeTimeProvider(May(20).AddHours(1)),
            publisher)
    {
        private const int PageSize = 4;

        public DateTime[] Source { get; set; } = [];
        public int? RefusesPage { get; set; }
        public Action? OnRequest { get; set; }
        public List<(DateTime? From, DateTime? To)> Requested { get; } = [];

        protected override string ConnectorSource => "probe-connector";
        public override string ServiceName => "Probe";
        public override List<SyncDataType> SupportedDataTypes => [SyncDataType.Glucose];
        protected override DateTime? InitialSyncFloor => null;

        protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TestConfig config) => [ResumeFamily.Glucose];

        protected override async Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken)
        {
            var result = new SyncResult { Success = true };
            var page = 0;
            var outcome = await CrawlAndPublishAsync<SensorGlucose>(
                Mark, await GlucoseFromAsync(request, Mark, cancellationToken), request.To, PagesAsync,
                record => record.Timestamp,
                async records => ++page != RefusesPage && await Publisher!.Glucose.PublishSensorGlucoseAsync(
                    records, ConnectorSource, WriteOrigin.Live, cancellationToken),
                PageSize, cancellationToken);
            RecordPublishOutcome(result, SyncDataType.Glucose, outcome);
            return result;
        }

        private async IAsyncEnumerable<SensorGlucose[]> PagesAsync(DateTime? from, DateTime? to)
        {
            Requested.Add((from, to));
            OnRequest?.Invoke();
            await Task.CompletedTask;
            foreach (var page in Source.Where(at => !(at < from) && !(at > to)).OrderDescending().Chunk(PageSize))
                yield return [.. page.Select(at => new SensorGlucose { LegacyId = $"r{at:yyyyMMdd}", Timestamp = at })];
        }
    }
}
