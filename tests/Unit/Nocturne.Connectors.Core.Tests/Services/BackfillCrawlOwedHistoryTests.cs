using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// History a crawl still owes stays owed until a crawl has read it: neither a range that ends below it nor a page
/// with no readable time ends the backfill.
/// </summary>
public class BackfillCrawlOwedHistoryTests
{
    public class TestConfig : BaseConnectorConfiguration;

    private const string Mark = "Treatments";
    private const string GapFrom = "Treatments.GapFrom";
    private const string GapTo = "Treatments.GapTo";
    private const int PageSize = 4;
    private const int WidestPageSize = 16;

    private static readonly DateTime Now = new(2023, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Owed = Utc(2023, 1);

    private readonly InMemoryConnectorStateStore _store = new();

    private static DateTime Utc(int year, int month) => new(year, month, 1, 0, 0, 0, DateTimeKind.Utc);

    private static string Written(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>One record a month from January 2021 to February 2023.</summary>
    private static string[] Monthly() =>
        [.. Enumerable.Range(0, 26).Select(month => Written(Utc(2021, 1).AddMonths(month)))];

    /// <summary>Times no calendar has, which sort above every month of 2022.</summary>
    private static string[] Undated(int count) =>
        [.. Enumerable.Range(0, count).Select(i => $"2022-12-32T00:00:00.{i:000}Z")];

    /// <summary><see cref="Monthly"/>, with the first page down from <see cref="Owed"/> holding only <paramref name="undated"/>.</summary>
    private static string[] WithUndatedOnTop(int undated) =>
        [.. Monthly().Where(at => at != Written(Owed)), .. Undated(undated)];

    private CrawlProbe Probe(string[] source) => new(new StoringConnectorPublisher(_store), source);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_that_ends_below_the_mark_leaves_the_history_above_it_owed(bool refused)
    {
        _store.Resume[Mark] = Owed;
        var probe = Probe(Monthly());
        probe.RefusesPage = refused ? 2 : null;

        await probe.SyncAsync(from: null, to: Utc(2022, 1));

        _store.Resume.Should().BeEquivalentTo(new Dictionary<string, DateTime> { [Mark] = Owed });

        probe.RefusesPage = null;
        await probe.SyncAsync(from: Utc(2023, 2), to: null);

        probe.Stored.Should().BeEquivalentTo(Monthly());
        _store.Resume.Should().NotContainKey(Mark);
    }

    [Theory]
    [InlineData(2023, 1)]
    [InlineData(2023, 2)]
    public async Task A_sync_that_ends_at_or_above_the_mark_reads_all_it_owes_and_clears_it(int year, int month)
    {
        _store.Resume[Mark] = Owed;

        await Probe(Monthly()).SyncAsync(from: null, to: Utc(year, month));

        _store.Resume.Should().BeEmpty();
    }

    [Theory]
    [InlineData(2022, 8, false)]
    [InlineData(2022, 9, true)]
    [InlineData(2022, 10, true)]
    public async Task A_sync_without_a_start_clears_the_gap_only_when_it_read_all_of_it(int year, int month, bool cleared)
    {
        _store.Resume[GapFrom] = Utc(2022, 3);
        _store.Resume[GapTo] = Utc(2022, 9);

        await Probe(Monthly()).SyncAsync(from: null, to: Utc(year, month));

        _store.Resume.Should().BeEquivalentTo(cleared
            ? []
            : new Dictionary<string, DateTime> { [GapFrom] = Utc(2022, 3), [GapTo] = Utc(2022, 9) });
    }

    [Theory]
    [InlineData(PageSize)]
    [InlineData(WidestPageSize - 1)]
    public async Task A_full_page_without_a_readable_time_is_widened_to_the_records_below_it(int undated)
    {
        var source = WithUndatedOnTop(undated);
        _store.Resume[Mark] = Owed;
        var probe = Probe(source);

        await probe.SyncAsync(from: null, to: Owed);

        probe.Stored.Should().BeEquivalentTo(source.Where(at => string.CompareOrdinal(at, Written(Owed)) <= 0));
        _store.Resume.Should().BeEmpty();
    }

    [Theory]
    [InlineData(WidestPageSize, int.MaxValue)]
    [InlineData(PageSize, PageSize)]
    public async Task A_page_without_a_readable_time_that_cannot_widen_fails_and_keeps_the_mark(int undated, int servesAtMost)
    {
        _store.Resume[Mark] = Owed;
        var probe = Probe(WithUndatedOnTop(undated));
        probe.ServesAtMost = servesAtMost;

        var sync = () => probe.SyncAsync(from: null, to: Owed);

        (await sync.Should().ThrowAsync<SourceFetchException>())
            .Which.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
        _store.Resume[Mark].Should().Be(Owed);
    }

    [Fact]
    public async Task A_history_that_ends_in_records_without_a_readable_time_is_read_to_its_end()
    {
        _store.Resume[Mark] = Owed;
        var probe = Probe(Undated(PageSize + 1));

        await probe.SyncAsync(from: null, to: Owed);

        probe.Stored.Should().HaveCount(PageSize + 1);
        _store.Resume.Should().BeEmpty();
    }

    [Fact]
    public async Task A_first_crawl_records_how_far_it_reached_from_the_first_page_with_a_time()
    {
        string[] source = [.. Undated(PageSize), .. Monthly().Where(at => string.CompareOrdinal(at, "2022-12") < 0)];

        await Probe(source).SyncAsync(from: null, to: null);

        _store.Resume.Should().BeEquivalentTo(new Dictionary<string, DateTime> { [$"{Mark}.Through"] = Utc(2022, 11) });
    }

    /// <summary>A source that orders and bounds created_at as text, as a legacy Nightscout does.</summary>
    private sealed class CrawlProbe(IConnectorPublisher publisher, string[] source)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            NullLogger<CrawlProbe>.Instance,
            new RecordingRetryDelayStrategy(),
            new FakeTimeProvider(Now),
            publisher)
    {
        public int? RefusesPage { get; set; }
        public int ServesAtMost { get; set; } = int.MaxValue;
        public HashSet<string> Stored { get; } = [];

        protected override string ConnectorSource => "probe-connector";
        public override string ServiceName => "Probe";
        public override List<SyncDataType> SupportedDataTypes => [SyncDataType.Boluses];

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task SyncAsync(DateTime? from, DateTime? to)
        {
            var page = 0;
            await CrawlAndPublishAsync<Treatment>(
                Mark, from, to, Pages,
                timeOf: t => UploaderTimestamp.ParseUtcDateTime(t.CreatedAt),
                publishAsync: records =>
                {
                    if (++page == RefusesPage)
                        return Task.FromResult(false);
                    Stored.UnionWith(records.Select(t => t.CreatedAt!));
                    return Task.FromResult(true);
                },
                PageSize, CancellationToken.None);
        }

        private IAsyncEnumerable<Treatment[]> Pages(DateTime? from, DateTime? to) =>
            BackwardTimePager.PageAsync<Treatment>(
                from, to, PageSize, WidestPageSize,
                (bound, count) =>
                {
                    Treatment[] served =
                    [
                        .. source
                            .Where(at => (from is null || string.CompareOrdinal(at, Written(from.Value)) >= 0)
                                && (bound is null || string.CompareOrdinal(at, Written(bound.Value)) <= 0))
                            .OrderByDescending(at => at, StringComparer.Ordinal)
                            .Take(Math.Min(count, ServesAtMost))
                            .Select(at => new Treatment { Id = at, CreatedAt = at }),
                    ];
                    return Task.FromResult(new TimePage<Treatment>(served, served.Length));
                },
                page => BackwardTimePager.OldestWrittenCreatedAt(page, t => t.CreatedAt),
                BackwardTimePager.CreatedAtAdmittedThrough,
                NullLogger.Instance, "probe", "treatments");
    }
}
