using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// Which reads of the basal feeds count as complete. Only a complete one reconciles the stored temp basals,
/// and every one still publishes what it read.
/// </summary>
public class GlookoConnectorServiceReadInFullTests
{
    private const string Scheduled = GlookoConstants.ScheduledBasalsPath;
    private const string Temporary = GlookoConstants.TemporaryBasalsPath;
    private const string Suspend = GlookoConstants.SuspendBasalsPath;

    private static readonly Dictionary<string, string> Properties = new()
    {
        [Scheduled] = "scheduledBasals",
        [Temporary] = "temporaryBasals",
        [Suspend] = "suspendBasals",
    };

    private static readonly DateTime Day = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);

    private static string Records(int count) =>
        string.Join(',', Enumerable.Repeat("""{"timestamp":"2026-12-03T10:00:00Z","rate":1,"duration":600}""", count));

    private static string Page(string feed, int count, string tail) => $"{{\"{Properties[feed]}\":[{Records(count)}]{tail}}}";

    private const string Last = ""","lastPage":true""";

    private static string Query(HttpRequestMessage request, string key) =>
        System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)[key]!;

    private static async Task<StoringConnectorPublisher> SyncAsync(
        FakeHttpHandler glooko, bool ssv2 = false, bool v3 = false, bool incremental = false,
        SyncDataType type = SyncDataType.TempBasals, DateTime? to = null)
    {
        var store = new StoringConnectorPublisher();
        var service = new GlookoConnectorService(
            new HttpClient(glooko), new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            NullLogger<GlookoConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(), new StaticGlookoTokenProvider(),
            TimeProvider.System, store, endpointPause: TimeSpan.Zero);
        var config = GlookoSyncHarness.Config(v3);
        config.UseSsv2Sync = ssv2;

        await service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [type],
                From = incremental ? null : Day,
                To = incremental ? null : to ?? Day.AddDays(1),
            },
            config, CancellationToken.None);

        return store;
    }

    private static void ShouldPublish(StoringConnectorPublisher store, bool reconciling)
    {
        store.Reconciles.Should().Equal(reconciling);
        store.Stored.Keys.Should().Contain(key => key.Type == nameof(TempBasal));
    }

    /// <summary>The other two basal feeds answer one span and the last page, and every other feed fails.</summary>
    private static FakeHttpHandler Glooko(string feed, params Func<HttpRequestMessage, HttpResponseMessage>[] answers)
    {
        var glooko = new FakeHttpHandler().On(feed, answers);
        foreach (var other in Properties.Keys.Where(path => path != feed))
            glooko.On(other, FakeHttpHandler.Json(Page(other, 1, Last)));
        return glooko;
    }

    public static TheoryData<string> BasalFeeds => [Scheduled, Temporary, Suspend];

    [Theory]
    [MemberData(nameof(BasalFeeds))]
    public async Task A_failed_basal_feed_leaves_the_batch_incomplete(string feed)
    {
        FakeHttpHandler Failing() => Glooko(feed, _ => FakeHttpHandler.Status(HttpStatusCode.InternalServerError));

        ShouldPublish(await SyncAsync(Failing()), reconciling: false);
        ShouldPublish(await SyncAsync(Failing(), ssv2: true), reconciling: false);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"lastPage":true}""")]
    [InlineData("""{"temporaryBasals":null,"lastPage":true}""")]
    [InlineData("""{"temporaryBasals":[],"lastPage":false}""")]
    public async Task An_answer_without_records_that_is_not_an_empty_last_page_leaves_the_batch_incomplete(string answer)
    {
        FakeHttpHandler Short() => Glooko(Temporary, _ => FakeHttpHandler.Json(answer));

        ShouldPublish(await SyncAsync(Short()), reconciling: false);
        ShouldPublish(await SyncAsync(Short(), ssv2: true), reconciling: false);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Feeds_read_to_their_last_page_are_a_complete_batch_whatever_the_other_feeds_did(int records)
    {
        FakeHttpHandler Whole() => Glooko(Temporary, _ => FakeHttpHandler.Json(Page(Temporary, records, Last)));

        ShouldPublish(await SyncAsync(Whole()), reconciling: true);
        ShouldPublish(await SyncAsync(Whole(), ssv2: true), reconciling: true);
    }

    [Fact]
    public async Task An_incremental_read_is_never_a_complete_batch() =>
        ShouldPublish(
            await SyncAsync(
                Glooko(Temporary, _ => FakeHttpHandler.Json(Page(Temporary, 1, Last))), ssv2: true, incremental: true),
            reconciling: false);

    [Theory]
    [InlineData(-1, "", true)]
    [InlineData(0, "", false)]
    [InlineData(0, Last, true)]
    [InlineData(-1, ""","lastPage":false""", false)]
    public async Task A_windowed_answer_is_complete_when_it_is_the_last_page_or_stays_below_the_limit(
        int overLimit, string tail, bool complete) =>
        ShouldPublish(
            await SyncAsync(Glooko(Temporary, request =>
                FakeHttpHandler.Json(Page(Temporary, int.Parse(Query(request, "limit")) + overLimit, tail)))),
            complete);

    [Fact]
    public async Task A_windowed_request_asks_for_one_record_per_five_minutes_and_for_the_last_ones_it_starts()
    {
        var limits = new List<(double Minutes, int Limit)>();
        await SyncAsync(Glooko(Temporary, request =>
        {
            limits.Add((
                (DateTimeOffset.Parse(Query(request, "endDate")) - DateTimeOffset.Parse(Query(request, "startDate"))).TotalMinutes,
                int.Parse(Query(request, "limit"))));
            return FakeHttpHandler.Json(Page(Temporary, 1, Last));
        }), to: Day.AddMinutes(12));

        limits.Should().NotBeEmpty().And.OnlyContain(asked => asked.Limit == (int)Math.Ceiling(asked.Minutes / 5));
    }

    [Fact]
    public async Task A_windowed_meter_feed_is_read_from_its_readings()
    {
        var store = await SyncAsync(
            new FakeHttpHandler().On(GlookoConstants.MeterReadingsPath, FakeHttpHandler.Json(
                """{"readings":[{"timestamp":"2026-12-03T10:00:00Z","value":12000,"guid":"meter-1"}]}""")),
            type: SyncDataType.ManualBG);

        store.Stored.Keys.Should().ContainSingle(key => key.Type == nameof(BGCheck));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"timestamp":"not a time","rate":1,"duration":600}""")]
    public async Task A_basal_record_the_mapper_cannot_read_leaves_the_batch_incomplete(string record)
    {
        FakeHttpHandler Unreadable() => Glooko(Temporary, _ => FakeHttpHandler.Json(
            $"{{\"temporaryBasals\":[{record},{Records(1)}]{Last}}}"));

        ShouldPublish(await SyncAsync(Unreadable()), reconciling: false);
        ShouldPublish(await SyncAsync(Unreadable(), ssv2: true), reconciling: false);
    }

    private static string NextPage(string cursor, bool last) =>
        Page(Temporary, 1, $",\"lastPage\":{(last ? "true" : "false")},\"lastUpdatedAt\":\"{cursor}\",\"lastGuid\":\"g\"");

    [Theory]
    [InlineData("b", true, true)]
    [InlineData("a", false, false)]
    public async Task A_cursor_read_is_complete_at_its_last_page_and_not_where_its_cursor_stops_moving(
        string secondCursor, bool last, bool complete) =>
        ShouldPublish(
            await SyncAsync(
                Glooko(Temporary,
                    _ => FakeHttpHandler.Json(NextPage("a", last: false)),
                    _ => FakeHttpHandler.Json(NextPage(secondCursor, last))),
                ssv2: true),
            complete);

    [Fact]
    public async Task A_cursor_read_that_stops_at_the_page_cap_leaves_the_batch_incomplete()
    {
        var page = 0;
        var glooko = Glooko(Temporary, _ => FakeHttpHandler.Json(NextPage($"c{page++}", last: false)));

        ShouldPublish(await SyncAsync(glooko, ssv2: true), reconciling: false);

        page.Should().Be(GlookoConstants.Ssv2MaxPages);
    }

    private static readonly string[] Series = ["scheduledBasal", "temporaryBasal", "suspendBasal", "lgsPlgs"];

    private static FakeHttpHandler Graph(string? missing) =>
        new FakeHttpHandler()
            .On(GlookoConstants.V3GraphDataPath, FakeHttpHandler.Json(
                $"{{\"series\":{{{string.Join(',', Series.Where(name => name != missing).Select((name, i) =>
                    $"\"{name}\":[{(i == 0 ? "{\"x\":1796292000,\"y\":1,\"duration\":600}" : "")}]"))}}}}}"))
            .On(GlookoConstants.V3HistoriesPath, FakeHttpHandler.Json("""{"histories":[]}"""));

    [Fact]
    public async Task A_null_graph_point_leaves_the_batch_incomplete()
    {
        var glooko = new FakeHttpHandler()
            .On(GlookoConstants.V3GraphDataPath, FakeHttpHandler.Json(
                """{"series":{"scheduledBasal":[null,{"x":1796292000,"y":1,"duration":600}],"temporaryBasal":[],"suspendBasal":[],"lgsPlgs":[]}}"""))
            .On(GlookoConstants.V3HistoriesPath, FakeHttpHandler.Json("""{"histories":[]}"""));

        ShouldPublish(await SyncAsync(glooko, v3: true), reconciling: false);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("scheduledBasal", false)]
    [InlineData("temporaryBasal", false)]
    [InlineData("suspendBasal", false)]
    [InlineData("lgsPlgs", false)]
    public async Task A_graph_answer_is_complete_when_it_carries_every_basal_series(string? missing, bool complete) =>
        ShouldPublish(await SyncAsync(Graph(missing), v3: true), complete);
}
