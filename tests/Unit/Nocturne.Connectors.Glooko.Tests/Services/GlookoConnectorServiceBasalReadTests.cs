using System.Globalization;
using System.Net;
using FluentAssertions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
///     What a batch read decides its temp basal publish: why it deletes nothing, which records count as read, and
///     that each batch is judged on its own feeds.
/// </summary>
public class GlookoConnectorServiceBasalReadTests
{
    private const string Scheduled = GlookoConstants.ScheduledBasalsPath;
    private const string Temporary = GlookoConstants.TemporaryBasalsPath;
    private const string Suspend = GlookoConstants.SuspendBasalsPath;
    private const string Kept = "[glooko-connector] The temp basal publish deletes no stored span: ";

    private static readonly Dictionary<string, string> Properties = new()
    {
        [Scheduled] = "scheduledBasals",
        [Temporary] = "temporaryBasals",
        [Suspend] = "suspendBasals",
    };

    private static readonly DateTime Day = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);

    private readonly ListLogger<GlookoConnectorService> _log = new();
    private readonly StoringConnectorPublisher _store = new();

    private async Task SyncAsync(
        FakeHttpHandler glooko, bool ssv2 = false, bool v3 = false, bool incremental = false, int days = 1)
    {
        var service = new GlookoConnectorService(
            new HttpClient(glooko), new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            _log, Mock.Of<IRetryDelayStrategy>(), new StaticGlookoTokenProvider(), TimeProvider.System, _store,
            endpointPause: TimeSpan.Zero);
        var config = GlookoSyncHarness.Config(v3);
        config.UseSsv2Sync = ssv2;

        await service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [SyncDataType.TempBasals],
                From = incremental ? null : Day.AddDays(-days),
                To = incremental ? null : Day,
            },
            config, CancellationToken.None);
    }

    private static DateTime Query(HttpRequestMessage request, string key) =>
        DateTime.Parse(
            System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)[key]!,
            CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string Wall(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static Func<HttpRequestMessage, HttpResponseMessage> Page(string feed, params string[] records) =>
        _ => FakeHttpHandler.Json(
            $"{{\"{Properties[feed]}\":[{string.Join(',', records)}],\"lastPage\":true,"
            + "\"lastUpdatedAt\":\"2026-12-04T00:00:00.000Z\",\"lastGuid\":\"g\"}");

    private static string Span(DateTime at) => $"{{\"timestamp\":\"{Wall(at)}\",\"rate\":1,\"duration\":600}}";

    private static string Span(HttpRequestMessage request) =>
        Span(request.RequestUri!.Query.Contains("startDate") ? Query(request, "startDate").AddHours(30) : Day);

    /// <summary>Each basal feed answers one span inside the window it was asked for, and the last page.</summary>
    private static FakeHttpHandler Glooko(params (string Feed, Func<HttpRequestMessage, HttpResponseMessage>[] Answers)[] overrides)
    {
        var glooko = new FakeHttpHandler();
        foreach (var feed in Properties.Keys)
            glooko.On(feed, overrides.FirstOrDefault(o => o.Feed == feed).Answers
                ?? [request => Page(feed, Span(request))(request)]);
        return glooko;
    }

    private IEnumerable<string> MissingWarnings =>
        _log.Warnings.Where(message => message.StartsWith("[glooko-connector] The Glooko graph answer", StringComparison.Ordinal));

    private IEnumerable<string> KeptLines => _log.Messages.Where(message => message.StartsWith(Kept, StringComparison.Ordinal));

    [Fact]
    public async Task A_complete_batch_says_nothing_and_reconciles()
    {
        await SyncAsync(Glooko());

        _store.Reconciles.Should().Equal(true);
        KeptLines.Should().BeEmpty();
    }

    [Fact]
    public async Task A_short_feed_is_named_once_per_publish()
    {
        await SyncAsync(Glooko((Temporary, [_ => FakeHttpHandler.Status(HttpStatusCode.InternalServerError)])));

        _store.Reconciles.Should().Equal(false);
        KeptLines.Should().Equal(Kept + $"not read to the end: {Temporary}");
    }

    [Fact]
    public async Task Records_the_mapper_could_not_read_are_counted_beside_the_short_feeds()
    {
        await SyncAsync(Glooko(
            (Temporary, [_ => FakeHttpHandler.Status(HttpStatusCode.InternalServerError)]),
            (Suspend, [_ => FakeHttpHandler.Status(HttpStatusCode.InternalServerError)]),
            (Scheduled, [request => Page(Scheduled, "null", """{"timestamp":"not a time"}""", Span(request))(request)])));

        KeptLines.Should().Equal(
            Kept + $"not read to the end: {Temporary}, {Suspend}; basal records the mapper could not read: 2");
    }

    [Fact]
    public async Task An_incremental_pass_says_so()
    {
        await SyncAsync(Glooko(), ssv2: true, incremental: true);

        _store.Reconciles.Should().Equal(false);
        KeptLines.Should().Equal(Kept + "an incremental pass reads only the records changed since its cursors");
    }

    private static readonly string[] BasalSeries = ["scheduledBasal", "temporaryBasal", "suspendBasal", "lgsPlgs"];

    private static FakeHttpHandler Graph(params string[][] missingByChunk)
    {
        var chunk = 0;
        return new FakeHttpHandler()
            .On(GlookoConstants.V3GraphDataPath, request =>
            {
                var missing = missingByChunk[Math.Min(chunk++, missingByChunk.Length - 1)];
                var x = new DateTimeOffset(Query(request, "startDate").AddHours(30)).ToUnixTimeSeconds();
                return FakeHttpHandler.Json(
                    $"{{\"series\":{{{string.Join(',', BasalSeries.Where(name => !missing.Contains(name)).Select(name =>
                        $"\"{name}\":[{{\"x\":{x},\"y\":1,\"duration\":600}}]"))}}}}}");
            })
            .On(GlookoConstants.V3HistoriesPath, FakeHttpHandler.Json("""{"histories":[]}"""));
    }

    private static string MissingWarning(string series) =>
        $"[glooko-connector] The Glooko graph answer is missing the series {series}, so temp basals Glooko removes "
        + "stay stored until they come back";

    /// <summary>A graph answer with every series, whose temporary basals start at the offsets from the window.</summary>
    private static FakeHttpHandler GraphOfTemporaries(
        Action<DateTime, DateTime> asked, string[] missing, params Func<DateTime, DateTime, DateTime>[] starts) =>
        new FakeHttpHandler()
            .On(GlookoConstants.V3GraphDataPath, request =>
            {
                var (from, to) = (Query(request, "startDate"), Query(request, "endDate"));
                asked(from, to);
                var points = string.Join(',', starts.Select(start =>
                    $"{{\"x\":{new DateTimeOffset(start(from, to)).ToUnixTimeSeconds()},\"y\":1,\"duration\":600}}"));
                return FakeHttpHandler.Json(
                    $"{{\"series\":{{{string.Join(',', BasalSeries.Where(name => !missing.Contains(name)).Select(name =>
                        $"\"{name}\":[{(name == "temporaryBasal" ? points : "")}]"))}}}}}");
            })
            .On(GlookoConstants.V3HistoriesPath, FakeHttpHandler.Json("""{"histories":[]}"""));

    private static string V3Id(DateTime at) => GlookoTempBasalId.V3Temporary.Of(new DateTimeOffset(at).ToUnixTimeSeconds());

    [Fact]
    public async Task A_missing_series_is_warned_of_once_per_sync_across_its_chunks()
    {
        await SyncAsync(Graph(["lgsPlgs"]), v3: true, days: 30);

        _store.Reconciles.Should().HaveCountGreaterThan(1).And.OnlyContain(reconcile => !reconcile);
        MissingWarnings.Should().Equal(MissingWarning("lgsPlgs"));
        KeptLines.Should().BeEmpty();
    }

    [Theory]
    [InlineData("scheduledBasal")]
    [InlineData("temporaryBasal")]
    [InlineData("suspendBasal")]
    [InlineData("lgsPlgs")]
    public async Task Each_missing_series_is_named(string series)
    {
        await SyncAsync(Graph([series]), v3: true);

        _store.Reconciles.Should().Equal(false);
        MissingWarnings.Should().Equal(MissingWarning(series));
    }

    [Fact]
    public async Task A_series_missing_only_in_a_later_chunk_is_warned_of_then()
    {
        await SyncAsync(Graph(["lgsPlgs"], ["lgsPlgs", "scheduledBasal", "suspendBasal"]), v3: true, days: 30);

        MissingWarnings.Should().Equal(MissingWarning("lgsPlgs"), MissingWarning("scheduledBasal, suspendBasal"));
    }

    [Fact]
    public async Task A_graph_answer_with_every_series_reconciles()
    {
        await SyncAsync(Graph([[]]), v3: true);

        _store.Reconciles.Should().Equal(true);
        MissingWarnings.Should().BeEmpty();
    }

    /// <summary>Spans at both edges of the window asked for count as read; one a second beyond either does not.</summary>
    [Fact]
    public async Task Only_the_spans_inside_the_window_asked_for_count_as_read_in_a_V2_batch()
    {
        DateTime from = default, to = default;
        await SyncAsync(Glooko((Temporary, [request =>
        {
            (from, to) = (Query(request, "startDate"), Query(request, "endDate"));
            return Page(Temporary,
                Span(from), Span(to), Span(from.AddSeconds(-1)), Span(to.AddSeconds(1)))(request);
        }])));

        string Id(DateTime at) => GlookoTempBasalId.V2Temporary.Of(at.Ticks);
        _store.TempBasalPublishes.Should().HaveCount(2);
        _store.TempBasalPublishes[0].Reconcile.Should().BeTrue();
        _store.TempBasalPublishes[0].LegacyIds.Should().Contain([Id(from), Id(to)])
            .And.NotContain([Id(from.AddSeconds(-1)), Id(to.AddSeconds(1))]);
        _store.TempBasalPublishes[1].Reconcile.Should().BeFalse();
        _store.TempBasalPublishes[1].LegacyIds.Should().Equal(Id(from.AddSeconds(-1)), Id(to.AddSeconds(1)));
    }

    [Fact]
    public async Task A_span_from_before_a_ranged_cursor_read_does_not_count_as_read()
    {
        DateTime from = default;
        await SyncAsync(Glooko((Temporary, [request =>
        {
            from = Query(request, "startDate");
            return Page(Temporary, Span(from), Span(from.AddSeconds(-1)))(request);
        }])), ssv2: true);

        string Id(DateTime at) => GlookoTempBasalId.V2Temporary.Of(at.Ticks);
        _store.TempBasalPublishes.Should().HaveCount(2);
        _store.TempBasalPublishes[0].Reconcile.Should().BeTrue();
        _store.TempBasalPublishes[0].LegacyIds.Should().Contain(Id(from));
        _store.TempBasalPublishes[1].Reconcile.Should().BeFalse();
        _store.TempBasalPublishes[1].LegacyIds.Should().Equal(Id(from.AddSeconds(-1)));
    }

    [Fact]
    public async Task Only_the_spans_inside_the_window_asked_for_count_as_read_in_a_V3_batch()
    {
        DateTime from = default, to = default;
        await SyncAsync(GraphOfTemporaries((start, end) => (from, to) = (start, end), [],
            (start, _) => start.AddHours(30), (start, _) => start.AddSeconds(-1), (_, end) => end.AddSeconds(1)),
            v3: true);

        _store.TempBasalPublishes.Should().HaveCount(2);
        _store.TempBasalPublishes[0].Reconcile.Should().BeTrue();
        _store.TempBasalPublishes[0].LegacyIds.Should().Equal(V3Id(from.AddHours(30)));
        _store.TempBasalPublishes[1].Reconcile.Should().BeFalse();
        _store.TempBasalPublishes[1].LegacyIds.Should().BeEquivalentTo([V3Id(from.AddSeconds(-1)), V3Id(to.AddSeconds(1))]);
    }

    /// <summary>
    ///     A ranged cursor read asks for no end, so its window ends a day after the sync's, which is three days
    ///     after the start it sends for a sync of one day.
    /// </summary>
    [Fact]
    public async Task A_span_from_after_a_ranged_cursor_read_does_not_count_as_read()
    {
        DateTime from = default;
        await SyncAsync(Glooko((Temporary, [request =>
        {
            from = Query(request, "startDate");
            var to = from.AddDays(3);
            return Page(Temporary, Span(to), Span(to.AddSeconds(1)))(request);
        }])), ssv2: true);

        string Id(DateTime at) => GlookoTempBasalId.V2Temporary.Of(at.Ticks);
        _store.TempBasalPublishes.Should().HaveCount(2);
        _store.TempBasalPublishes[0].Reconcile.Should().BeTrue();
        _store.TempBasalPublishes[0].LegacyIds.Should().Contain(Id(from.AddDays(3)));
        _store.TempBasalPublishes[1].Reconcile.Should().BeFalse();
        _store.TempBasalPublishes[1].LegacyIds.Should().Equal(Id(from.AddDays(3).AddSeconds(1)));
    }

    [Fact]
    public async Task A_batch_with_no_span_inside_its_window_gives_no_reason()
    {
        await SyncAsync(Glooko(
            (Temporary, [_ => FakeHttpHandler.Status(HttpStatusCode.InternalServerError)]),
            (Scheduled, [request => Page(Scheduled, Span(Query(request, "startDate").AddSeconds(-1)))(request)]),
            (Suspend, [request => Page(Suspend, Span(Query(request, "endDate").AddSeconds(1)))(request)])));

        _store.Reconciles.Should().Equal(false);
        KeptLines.Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_series_is_warned_of_when_no_span_is_inside_the_window()
    {
        await SyncAsync(GraphOfTemporaries((_, _) => { }, ["lgsPlgs"], (start, _) => start.AddSeconds(-1)), v3: true);

        _store.Reconciles.Should().Equal(false);
        MissingWarnings.Should().Equal(MissingWarning("lgsPlgs"));
    }

    [Fact]
    public async Task A_feed_read_in_full_in_one_chunk_is_short_in_the_next_that_does_not_read_it()
    {
        await SyncAsync(
            Glooko((Temporary, [request => Page(Temporary, Span(request))(request),
                _ => FakeHttpHandler.Status(HttpStatusCode.InternalServerError)])),
            days: 20);

        _store.Reconciles.Should().Equal(true, false);
    }

    [Fact]
    public async Task A_cursor_pass_run_again_after_a_rejected_session_judges_its_feeds_afresh()
    {
        var suspensions = 0;
        var glooko = Glooko((Temporary, [request => Page(Temporary, Span(Day.AddHours(-10)))(request),
            _ => FakeHttpHandler.Status(HttpStatusCode.InternalServerError)]),
            (GlookoConstants.SuspendBasalsPath,
            [
                _ =>
                {
                    suspensions++;
                    return FakeHttpHandler.Status(HttpStatusCode.Forbidden);
                },
                _ =>
                {
                    suspensions++;
                    return FakeHttpHandler.Json("""{"suspendBasals":[],"lastPage":true}""");
                },
            ]));

        await SyncAsync(glooko, ssv2: true);

        suspensions.Should().Be(2);
        _store.Reconciles.Should().Equal(false);
    }
}
