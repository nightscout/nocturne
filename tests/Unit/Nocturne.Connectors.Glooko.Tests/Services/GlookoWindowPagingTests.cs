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
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>A V2 answer that Glooko cut off: the rest is read, or the run says that records are missing.</summary>
public class GlookoWindowPagingTests
{
    private const string Readings = GlookoConstants.CgmReadingsPath;
    private const string NotAll = "Glooko sent only a part of Glucose";

    private static readonly DateTime Day = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);

    private static Func<HttpRequestMessage, HttpResponseMessage> Page(int first, int count, string tail) => _ =>
        FakeHttpHandler.Json($$"""
            {"readings":[{{string.Join(',', Enumerable.Range(first, count).Select(i =>
                $$"""{"guid":"g{{i}}","display_time":"{{Day.AddMinutes(i):yyyy-MM-ddTHH:mm:ssZ}}","bg_value":12000}"""))}}]{{tail}}}
            """);

    private static string Cursor(string at, bool? last = false) =>
        (last is { } known ? $",\"lastPage\":{(known ? "true" : "false")}" : "")
        + $",\"lastUpdatedAt\":\"{at}\",\"lastGuid\":\"{at}\"";

    private static async Task<(SyncResult Result, int Stored, FakeHttpHandler Glooko)> SyncAsync(
        params Func<HttpRequestMessage, HttpResponseMessage>[] answers)
    {
        var store = new StoringConnectorPublisher();
        var glooko = new FakeHttpHandler(_ => FakeHttpHandler.Json("{}")).On(Readings, answers);
        var service = new GlookoConnectorService(
            new HttpClient(glooko), new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            NullLogger<GlookoConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(), new StaticGlookoTokenProvider(),
            TimeProvider.System, store, endpointPause: TimeSpan.Zero);

        // With a day of padding on each side the window is four days, so the limit is 1152 records.
        var result = await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose], From = Day, To = Day.AddDays(2) },
            GlookoSyncHarness.Config(useV3Api: false), CancellationToken.None);

        return (result, store.Stored.Keys.Count(key => key.Type == nameof(SensorGlucose)), glooko);
    }

    private static IEnumerable<string?> Asked(FakeHttpHandler glooko, string key) =>
        glooko.Requests.Where(r => r.Url.Contains(Readings)).Select(r => System.Web.HttpUtility.ParseQueryString(r.Uri!.Query)[key]);

    [Fact]
    public async Task The_next_page_is_read_from_the_cursor_of_the_last_one_over_the_same_window()
    {
        var (result, stored, glooko) = await SyncAsync(
            Page(0, 3, Cursor("a")), Page(3, 3, Cursor("b")), Page(6, 1, Cursor("c", last: true)));

        result.Success.Should().BeTrue();
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(7);
        stored.Should().Be(7);
        Asked(glooko, "lastUpdatedAt").Skip(1).Should().Equal("a", "b");
        Asked(glooko, "lastGuid").Should().Equal(GlookoConstants.LegacyLastGuid, "a", "b");
        Asked(glooko, "startDate").Distinct().Should().ContainSingle();
        Asked(glooko, "limit").Distinct().Should().Equal("1152");
    }

    [Fact]
    public async Task An_answer_as_long_as_the_limit_that_says_nothing_of_pages_is_read_on_from()
    {
        var (result, stored, _) = await SyncAsync(Page(0, 1152, Cursor("a", last: null)), Page(1152, 5, Cursor("b", last: null)));

        result.Success.Should().BeTrue();
        stored.Should().Be(1157);
    }

    [Theory]
    [InlineData(1152, "")]
    [InlineData(3, ",\"lastPage\":false")]
    [InlineData(3, ",\"lastPage\":false,\"lastUpdatedAt\":7,\"lastGuid\":null")]
    public async Task An_answer_without_a_cursor_is_stored_and_the_run_says_that_records_are_missing(int records, string tail)
    {
        var (result, stored, glooko) = await SyncAsync(Page(0, records, tail));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.FetchFailed);
        result.Errors.Should().Equal(NotAll);
        stored.Should().Be(records);
        glooko.CallsTo(Readings).Should().Be(1);
    }

    [Theory]
    [InlineData(1151, "")]
    [InlineData(1152, ",\"lastPage\":true")]
    [InlineData(0, ",\"lastPage\":false")]
    public async Task An_answer_that_is_not_cut_off_is_read_once_and_reports_nothing(int records, string tail)
    {
        var (result, stored, glooko) = await SyncAsync(Page(0, records, tail));

        result.Success.Should().BeTrue();
        stored.Should().Be(records);
        glooko.CallsTo(Readings).Should().Be(1);
    }

    /// <summary>A route that does not read the cursor. The same records twice would double a dose without a guid.</summary>
    [Theory]
    [InlineData(",\"lastPage\":false,\"lastUpdatedAt\":\"a\",\"lastGuid\":\"a\"")]
    [InlineData(",\"lastPage\":false,\"lastGuid\":\"a\"")]
    public async Task The_same_page_again_is_not_stored_twice(string tail)
    {
        var (result, _, glooko) = await SyncAsync(Page(0, 3, tail));

        result.Errors.Should().Equal(NotAll);
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(3);
        glooko.CallsTo(Readings).Should().Be(2);
    }

    [Fact]
    public async Task A_later_page_that_fails_costs_only_the_records_after_it()
    {
        var (result, stored, _) = await SyncAsync(
            Page(0, 3, Cursor("a")), _ => FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
        result.Errors.Should().Equal(NotAll);
        stored.Should().Be(3);
    }

    [Fact]
    public async Task A_later_page_without_records_of_the_feed_is_reported()
    {
        var (result, stored, _) = await SyncAsync(Page(0, 3, Cursor("a")), _ => FakeHttpHandler.Json("{}"));

        result.Errors.Should().Equal(NotAll);
        stored.Should().Be(3);
    }

    [Fact]
    public async Task A_later_last_page_without_a_list_ends_the_feed()
    {
        var (result, stored, _) = await SyncAsync(
            Page(0, 3, Cursor("a")), _ => FakeHttpHandler.Json("""{"lastPage":true}"""));

        result.Success.Should().BeTrue();
        stored.Should().Be(3);
    }
}
