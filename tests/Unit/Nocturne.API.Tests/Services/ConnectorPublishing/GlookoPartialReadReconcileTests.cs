using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// Glooko syncs run through the connector into the store. A sync that read only part of its range deletes no
/// stored span, and one that read all of it deletes the span Glooko removed.
/// </summary>
/// <remarks>A span is named by its hour on Glooko's clock, counted from midnight of the first day.</remarks>
[Trait("Category", "Unit")]
public sealed class GlookoPartialReadReconcileTests : IDisposable
{
    private static readonly DateTime Midnight = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();
    private readonly Dictionary<string, double[]> _feeds = [];
    private readonly HashSet<string> _failing = [];
    private readonly Dictionary<string, object?> _unreadable = [];
    private readonly GlookoConnectorService _service;

    public GlookoPartialReadReconcileTests()
    {
        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Treatments).Returns(_store.Publisher);
        publisher.SetupGet(p => p.State).Returns(new InMemoryConnectorStateStore());
        _service = new GlookoConnectorService(
            new HttpClient(new FakeHttpHandler(Answer)),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            NullLogger<GlookoConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new SignedInTokenProvider(),
            TimeProvider.System,
            publisher.Object,
            endpointPause: TimeSpan.Zero);
    }

    public void Dispose() => _store.Dispose();

    private static readonly Dictionary<string, (string Records, string Series)> Feeds = new()
    {
        [GlookoConstants.ScheduledBasalsPath] = ("scheduledBasals", "scheduledBasal"),
        [GlookoConstants.TemporaryBasalsPath] = ("temporaryBasals", "temporaryBasal"),
        [GlookoConstants.SuspendBasalsPath] = ("suspendBasals", "suspendBasal"),
    };

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == GlookoConstants.V3GraphDataPath)
            return FakeHttpHandler.Json(JsonSerializer.Serialize(new
            {
                series = Feeds
                    .ToDictionary(feed => feed.Value.Series, feed => Hours(feed.Key).Select(hour => (object?)new
                    {
                        x = new DateTimeOffset(Midnight.AddHours(hour)).ToUnixTimeSeconds(),
                        y = 1,
                        duration = 600,
                    }).Concat(Unreadable(feed.Key)))
                    .Append(new("lgsPlgs", [])).ToDictionary(),
            }));
        if (!Feeds.TryGetValue(path, out var property))
            return FakeHttpHandler.Json("{}");
        if (_failing.Contains(path))
            return FakeHttpHandler.Status(HttpStatusCode.InternalServerError);

        return FakeHttpHandler.Json(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [property.Records] = Hours(path)
                .Select(hour => (object?)new { timestamp = Wall(hour), rate = 1, duration = 600 })
                .Concat(Unreadable(path)),
            ["lastPage"] = true,
            ["lastUpdatedAt"] = "2026-12-05T00:00:00.000Z",
            ["lastGuid"] = "last",
        }));
    }

    private double[] Hours(string feed) => _feeds.GetValueOrDefault(feed, []);

    private IEnumerable<object?> Unreadable(string feed) => _unreadable.TryGetValue(feed, out var record) ? [record] : [];

    private static string Wall(double hour) =>
        Midnight.AddHours(hour).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private async Task<SyncResult> SyncAsync(Api api, bool ranged) =>
        await _service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [SyncDataType.TempBasals],
                From = ranged ? Midnight : null,
                To = ranged ? Midnight.AddDays(3) : null,
            },
            new GlookoConnectorConfiguration
            {
                Email = "user@example.com",
                Password = "secret",
                Server = GlookoConstants.RegionEU,
                UseV3Api = api == Api.V3,
                UseSsv2Sync = api == Api.Ssv2,
            },
            CancellationToken.None);

    private async Task<List<string?>> IdsAsync(bool deleted) =>
        await _store.Context.TempBasals.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.DeletedAt != null == deleted).Select(t => t.LegacyId).ToListAsync();

    private static string Id(GlookoTempBasalId kind, double hour) => kind.Of(Midnight.AddHours(hour).Ticks);

    public enum Api
    {
        V2,
        V3,
        Ssv2,
    }

    [Fact]
    public async Task An_incremental_sync_that_catches_up_one_feed_deletes_no_span_of_a_feed_read_the_run_before()
    {
        _failing.Add(GlookoConstants.ScheduledBasalsPath);
        _feeds[GlookoConstants.TemporaryBasalsPath] = [10.5, 11.5];
        _feeds[GlookoConstants.SuspendBasalsPath] = [10.75];
        (await SyncAsync(Api.Ssv2, ranged: false)).Success.Should().BeFalse();

        _failing.Clear();
        _feeds.Clear();
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12];
        (await SyncAsync(Api.Ssv2, ranged: false)).Success.Should().BeTrue();

        (await IdsAsync(deleted: true)).Should().BeEmpty();
        (await IdsAsync(deleted: false)).Should().HaveCount(6);
    }

    [Fact]
    public async Task An_incremental_sync_of_a_late_update_and_the_newest_spans_deletes_none_between_them()
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [.. Enumerable.Range(0, 24)];
        await SyncAsync(Api.Ssv2, ranged: false);

        _feeds[GlookoConstants.ScheduledBasalsPath] = [3, 24, 25];
        (await SyncAsync(Api.Ssv2, ranged: false)).Success.Should().BeTrue();

        (await IdsAsync(deleted: true)).Should().BeEmpty();
        (await IdsAsync(deleted: false)).Should().HaveCount(26);
    }

    [Theory]
    [InlineData(Api.V2)]
    [InlineData(Api.Ssv2)]
    public async Task A_batch_whose_temporary_basals_feed_failed_deletes_no_span(Api api)
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12];
        _feeds[GlookoConstants.TemporaryBasalsPath] = [10.5, 11.5];
        await SyncAsync(api, ranged: true);

        _failing.Add(GlookoConstants.TemporaryBasalsPath);
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12, 13];
        (await SyncAsync(api, ranged: true)).Success.Should().BeFalse();

        (await IdsAsync(deleted: true)).Should().BeEmpty();
        (await IdsAsync(deleted: false)).Should().HaveCount(6).And.Contain(Id(GlookoTempBasalId.V2Scheduled, 13));
    }

    [Theory]
    [InlineData(Api.V2)]
    [InlineData(Api.V3)]
    [InlineData(Api.Ssv2)]
    public async Task A_batch_that_read_its_whole_range_deletes_the_span_Glooko_removed(Api api)
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12];
        _feeds[GlookoConstants.TemporaryBasalsPath] = [10.5, 11.5];
        await SyncAsync(api, ranged: true);

        _feeds[GlookoConstants.TemporaryBasalsPath] = [10.5];
        (await SyncAsync(api, ranged: true)).Success.Should().BeTrue();

        var removed = Midnight.AddHours(11.5);
        (await IdsAsync(deleted: true)).Should().Equal(api == Api.V3
            ? GlookoTempBasalId.V3Temporary.Of(new DateTimeOffset(removed).ToUnixTimeSeconds())
            : Id(GlookoTempBasalId.V2Temporary, 11.5));
        (await IdsAsync(deleted: false)).Should().HaveCount(4);
    }

    /// <remarks>
    ///     A ranged cursor read asks from a day before the range, so hours -36 and -40 are before what it asked for.
    ///     Glooko sends the span at -40 again, and the stored one at -36 between it and the window is not read.
    /// </remarks>
    [Fact]
    public async Task A_ranged_cursor_read_holding_a_span_from_before_its_window_deletes_none_between_them()
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12];
        _feeds[GlookoConstants.TemporaryBasalsPath] = [-40, -36, 10.5, 11.5];
        await SyncAsync(Api.Ssv2, ranged: true);

        _feeds[GlookoConstants.TemporaryBasalsPath] = [-40, 10.5, 11.5];
        (await SyncAsync(Api.Ssv2, ranged: true)).Success.Should().BeTrue();

        (await IdsAsync(deleted: true)).Should().BeEmpty();
        (await IdsAsync(deleted: false)).Should().HaveCount(7).And.Contain(Id(GlookoTempBasalId.V2Temporary, -36));
    }

    /// <remarks>
    ///     The span at 11:30 comes back in a form the mapper cannot read. Sent as nothing at all, it is deleted
    ///     (<see cref="A_batch_that_read_its_whole_range_deletes_the_span_Glooko_removed"/>).
    /// </remarks>
    [Theory]
    [InlineData(Api.V2, null)]
    [InlineData(Api.V2, "")]
    [InlineData(Api.V2, "not a time")]
    [InlineData(Api.Ssv2, null)]
    [InlineData(Api.Ssv2, "not a time")]
    [InlineData(Api.V3, null)]
    public async Task A_batch_holding_a_basal_record_the_mapper_cannot_read_deletes_no_span(Api api, string? timestamp)
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12];
        _feeds[GlookoConstants.TemporaryBasalsPath] = [10.5, 11.5];
        await SyncAsync(api, ranged: true);

        _feeds[GlookoConstants.TemporaryBasalsPath] = [10.5];
        _unreadable[GlookoConstants.TemporaryBasalsPath] =
            timestamp is null ? null : new { timestamp, rate = 1, duration = 600 };
        (await SyncAsync(api, ranged: true)).Success.Should().BeTrue();

        (await IdsAsync(deleted: true)).Should().BeEmpty();
        (await IdsAsync(deleted: false)).Should().HaveCount(5);
    }

    private sealed class SignedInTokenProvider() : GlookoAuthTokenProvider(
        new HttpClient(), new ConnectorTokenCache(TimeProvider.System),
        new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null), ResolvedTenant.Accessor(),
        NullLogger<GlookoAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), TimeProvider.System)
    {
        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            GlookoConnectorConfiguration config, CancellationToken cancellationToken) =>
            Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((
                "session", DateTime.UtcNow.AddHours(1),
                new Dictionary<string, string>
                {
                    ["UserData"] = JsonSerializer.Serialize(
                        new GlookoUserData { User = new GlookoUserLogin { GlookoCode = "eu-test-code" } }),
                }));
    }
}
