using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Connectors;
using GlookoUserData = Nocturne.Connectors.Glooko.Services.GlookoUserData;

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
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private string? _profileZone;
    private double[] _boluses = [];

    /// <summary>How many hours the pump's clock is behind the general time of a V2 basal, or null when Glooko sends no pump time.</summary>
    private double? _pumpBehind;

    private int _offset;

    /// <summary>The hours at which every V2 basal feed also holds a deleted record.</summary>
    private double[] _deleted = [];
    private readonly InMemoryConnectorStateStore _state = new();

    /// <summary>The amounts of each V3 bolus, or null for none beside its graph value.</summary>
    private object? _bolusData;

    private DateTime _end = Midnight.AddDays(3);

    /// <summary>What every basal of the feeds is sent with.</summary>
    private (double? Rate, int Seconds) _sent = (1, 600);

    /// <summary>What Glooko answers for the account profile, or null when it refuses.</summary>
    private string? _account = "{}";

    private IReadOnlyList<TimezoneTimelineEntry> _history = [];

    public GlookoPartialReadReconcileTests()
    {
        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Treatments).Returns(_store.Publisher);
        publisher.SetupGet(p => p.State).Returns(_state);
        var history = new Mock<ITimezoneTimelineService>();
        history.Setup(h => h.GetTimelineAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _history);
        history.Setup(h => h.EnsureOriginAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string zone, CancellationToken _) =>
            {
                _history = [new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = zone, CreatedAt = Midnight }];
            })
            .ReturnsAsync(true);
        var profile = new Mock<ITherapySettingsResolver>();
        profile.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _profileZone);
        _service = new GlookoConnectorService(
            new HttpClient(new FakeHttpHandler(Answer)),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            NullLogger<GlookoConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new SignedInTokenProvider(),
            _clock,
            publisher.Object,
            timezoneTimelineService: history.Object,
            endpointPause: TimeSpan.Zero,
            therapySettings: profile.Object);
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
        if (path == GlookoConstants.V3UsersPath)
            return _account is null ? FakeHttpHandler.Status(HttpStatusCode.NotFound) : FakeHttpHandler.Json(_account);
        if (path == GlookoConstants.V3GraphDataPath)
            return FakeHttpHandler.Json(JsonSerializer.Serialize(new
            {
                series = Feeds
                    .ToDictionary(feed => feed.Value.Series, feed => Hours(feed.Key).Select(hour => (object?)new
                    {
                        x = Unix(hour),
                        y = _sent.Rate,
                        duration = _sent.Seconds,
                    }).Concat(Unreadable(feed.Key)))
                    .Append(new("lgsPlgs", []))
                    .Append(new("deliveredBolus", _boluses.Select(hour => (object?)new { x = Unix(hour), y = 2.5, data = _bolusData })))
                    .ToDictionary(),
            }));
        if (!Feeds.TryGetValue(path, out var property))
            return FakeHttpHandler.Json("{}");
        if (_failing.Contains(path))
            return FakeHttpHandler.Status(HttpStatusCode.InternalServerError);

        return FakeHttpHandler.Json(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [property.Records] = Hours(path)
                .Select(hour => (object?)new
                {
                    timestamp = Wall(hour),
                    pumpTimestamp = _pumpBehind is { } behind ? Wall(hour - behind) : null,
                    rate = _sent.Rate,
                    duration = _sent.Seconds,
                })
                .Concat(_deleted.Select(hour => (object?)new { timestamp = Wall(hour), rate = 3, duration = 60, softDeleted = true }))
                .Concat(Unreadable(path)),
            ["lastPage"] = true,
            ["lastUpdatedAt"] = "2026-12-05T00:00:00.000Z",
            ["lastGuid"] = "last",
        }));
    }

    private double[] Hours(string feed) => _feeds.GetValueOrDefault(feed, []);

    private IEnumerable<object?> Unreadable(string feed) => _unreadable.TryGetValue(feed, out var record) ? [record] : [];

    private static long Unix(double hour) => new DateTimeOffset(Midnight.AddHours(hour)).ToUnixTimeSeconds();

    private static string Wall(double hour) =>
        Midnight.AddHours(hour).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private async Task<SyncResult> SyncAsync(Api api, bool ranged, params SyncDataType[] others) =>
        await _service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [SyncDataType.TempBasals, .. others],
                From = ranged ? Midnight : null,
                To = ranged ? _end : null,
            },
            new GlookoConnectorConfiguration
            {
                Email = "user@example.com",
                Password = "secret",
                Server = GlookoConstants.RegionEU,
                TimezoneOffset = _offset,
                UseV3Api = api == Api.V3,
                UseSsv2Sync = api == Api.Ssv2,
            },
            CancellationToken.None);

    private async Task<List<string?>> IdsAsync(bool deleted) =>
        await _store.Context.TempBasals.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.DeletedAt != null == deleted).Select(t => t.LegacyId).ToListAsync();

    private async Task<List<DateTime>> StartsAsync() =>
        await _store.Context.TempBasals.AsNoTracking()
            .OrderBy(t => t.Timestamp).Select(t => t.Timestamp).ToListAsync();

    private static string Id(GlookoTempBasalId kind, double hour) => kind.Of(Midnight.AddHours(hour).Ticks);

    public enum Api
    {
        V2,
        V3,
        Ssv2,
    }

    [Theory]
    [InlineData(Api.V2, 10)]
    [InlineData(Api.Ssv2, 10)]
    [InlineData(Api.V2, -5)]
    [InlineData(Api.Ssv2, -5)]
    public async Task A_stored_basal_moves_to_the_pump_clock_when_it_is_read_again_and_is_stored_once(Api api, int zone)
    {
        _offset = zone;
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12];
        _feeds[GlookoConstants.TemporaryBasalsPath] = [10.5];
        _feeds[GlookoConstants.SuspendBasalsPath] = [11.5];
        await SyncAsync(api, ranged: true);
        var ids = await IdsAsync(deleted: false);

        _pumpBehind = 1;
        (await SyncAsync(api, ranged: true)).Success.Should().BeTrue();

        (await StartsAsync()).Should().Equal(new[] { 9, 9.5, 10, 10.5, 11 }.Select(hour => Midnight.AddHours(hour - zone)));
        (await IdsAsync(deleted: false)).Should().BeEquivalentTo(ids);
        (await IdsAsync(deleted: true)).Should().BeEmpty();
        (await _store.Context.TempBasals.AsNoTracking().ToListAsync()).Should()
            .OnlyContain(span => span.EndTimestamp == span.Timestamp.AddMinutes(10));
    }

    [Fact]
    public async Task A_move_the_store_refuses_fails_the_run_and_keeps_the_cursor_for_the_next()
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11];
        await SyncAsync(Api.Ssv2, ranged: true);
        _pumpBehind = 1;

        // The move settles before the publish does, so only the move meets the fault.
        _store.WhileSettling = () =>
        {
            _store.WhileSettling = null;
            throw new StoreDown();
        };
        (await SyncAsync(Api.Ssv2, ranged: false)).Success.Should().BeFalse();
        _state.Vendor.Should().NotContainKey(GlookoConstants.Ssv2CursorKey(GlookoConstants.ScheduledBasalsPath, SyncDataType.TempBasals));

        (await SyncAsync(Api.Ssv2, ranged: false)).Success.Should().BeTrue();
        (await StartsAsync()).Should().Equal(Midnight.AddHours(9), Midnight.AddHours(10));
    }

    [Fact]
    public async Task A_basal_put_in_place_of_a_deleted_one_is_stored_at_the_pump_clock()
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 12];
        await SyncAsync(Api.Ssv2, ranged: true);
        await _store.Context.TempBasals.ExecuteUpdateAsync(set => set.SetProperty(span => span.Rate, 3));
        _pumpBehind = 1;
        _deleted = [10];

        (await SyncAsync(Api.Ssv2, ranged: false)).Success.Should().BeTrue();

        (await _store.Context.TempBasals.AsNoTracking().OrderBy(span => span.Timestamp).ToListAsync())
            .Select(span => (span.Timestamp, span.Rate)).Should()
            .Equal((Midnight.AddHours(9), (double?)1), (Midnight.AddHours(11), 1));
    }

    /// <summary>The id holds the general time, which is the same for both.</summary>
    [Fact]
    public async Task A_basal_that_replaces_a_deleted_one_at_another_pump_time_starts_there()
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 14];
        _pumpBehind = 1;
        await SyncAsync(Api.Ssv2, ranged: true);

        _pumpBehind = 2;
        _deleted = [10];
        (await SyncAsync(Api.Ssv2, ranged: false)).Success.Should().BeTrue();

        (await BasalsAsync()).Should().Equal((8, 1, 600), (13, 1, 600));
    }

    private sealed class StoreDown() : System.Data.Common.DbException("The store is down.");

    [Fact]
    public async Task A_basal_a_person_moved_stays_when_it_is_read_again()
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 12];
        _pumpBehind = 1;
        await SyncAsync(Api.V2, ranged: true);
        var edited = Midnight.AddHours(9.25);
        var stored = await _store.Context.TempBasals.SingleAsync(span => span.Timestamp == Midnight.AddHours(9));
        stored.Timestamp = edited;
        await _store.Context.SaveChangesAsync();

        (await SyncAsync(Api.V2, ranged: true)).Success.Should().BeTrue();

        (await StartsAsync()).Should().Equal(edited, Midnight.AddHours(11));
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

    /// <remarks>In the V2 case the short feed keeps the window from being reconciled, so only the id removes the span.</remarks>
    [Theory]
    [InlineData(Api.V2)]
    [InlineData(Api.Ssv2)]
    public async Task A_span_Glooko_sends_as_deleted_is_removed_when_the_batch_deletes_no_other(Api api)
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12];
        await SyncAsync(api, ranged: api == Api.V2);

        _failing.Add(GlookoConstants.TemporaryBasalsPath);
        _feeds[GlookoConstants.ScheduledBasalsPath] = [12];
        _unreadable[GlookoConstants.ScheduledBasalsPath] =
            new { timestamp = Wall(11), rate = 1, duration = 600, softDeleted = true };
        await SyncAsync(api, ranged: api == Api.V2);

        (await IdsAsync(deleted: true)).Should().Equal(Id(GlookoTempBasalId.V2Scheduled, 11));
        (await IdsAsync(deleted: false)).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_new_span_at_the_start_of_a_deleted_one_takes_its_place()
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11];
        await SyncAsync(Api.Ssv2, ranged: false);

        _unreadable[GlookoConstants.ScheduledBasalsPath] =
            new { timestamp = Wall(11), rate = 3, duration = 600, softDeleted = true };
        _sent = (0.4, 600);
        (await SyncAsync(Api.Ssv2, ranged: false)).Success.Should().BeTrue();

        (await IdsAsync(deleted: true)).Should().BeEmpty();
        (await BasalsAsync()).Should().Equal((10, 0.4, 600), (11, 0.4, 600));
    }

    private async Task<List<(double Hour, double? Rate, double? Seconds)>> BasalsAsync() =>
        [.. (await _store.Context.TempBasals.AsNoTracking().OrderBy(t => t.Timestamp).ToListAsync())
            .Select(t => ((t.Timestamp - Midnight).TotalHours, t.Rate, (t.EndTimestamp - t.Timestamp)?.TotalSeconds))];

    [Theory]
    [InlineData(Api.V2, 0.5, 600)]
    [InlineData(Api.V2, 1.0, 900)]
    [InlineData(Api.V3, 0.5, 600)]
    [InlineData(Api.V3, 1.0, 300)]
    [InlineData(Api.Ssv2, 0.5, 600)]
    [InlineData(Api.Ssv2, 1.0, 900)]
    public async Task A_basal_sent_again_with_another_rate_or_length_has_the_new_one_on_the_same_row(Api api, double rate, int seconds)
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11];
        await SyncAsync(api, ranged: true);
        var rows = await _store.Context.TempBasals.AsNoTracking().Select(t => t.Id).ToListAsync();

        _sent = (rate, seconds);
        (await SyncAsync(api, ranged: true)).Success.Should().BeTrue();

        (await BasalsAsync()).Should().Equal((10, rate, seconds), (11, rate, seconds));
        (await _store.Context.TempBasals.IgnoreQueryFilters().AsNoTracking().Select(t => t.Id).ToListAsync())
            .Should().BeEquivalentTo(rows);

        _store.Changes.Clear();
        await SyncAsync(api, ranged: true);
        _store.Changes.Changes.Should().NotContain(change => change.HasRecords, "an unchanged basal is not written again");
    }

    [Theory]
    [InlineData(Api.V2)]
    [InlineData(Api.Ssv2)]
    public async Task A_basal_stored_at_its_general_time_takes_the_pump_clock_and_the_new_values_at_once(Api api)
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11];
        await SyncAsync(api, ranged: true);

        _pumpBehind = 1;
        _sent = (0.5, 900);
        (await SyncAsync(api, ranged: true)).Success.Should().BeTrue();

        (await BasalsAsync()).Should().Equal((9, 0.5, 900), (10, 0.5, 900));
    }

    /// <summary>The read goes to hour 96. By its general time the basal ends an hour before that, and by the pump's clock at it.</summary>
    [Fact]
    public async Task A_basal_that_reaches_the_end_of_the_range_by_the_pump_clock_keeps_its_stored_length()
    {
        _pumpBehind = -1;
        _sent = (1, 7200);
        _feeds[GlookoConstants.ScheduledBasalsPath] = [93, 94];
        await SyncAsync(Api.V2, ranged: true);

        _sent = (1, 3600);
        await SyncAsync(Api.V2, ranged: true);

        (await BasalsAsync()).Should().Equal((94, 1, 3600), (95, 1, 7200));
    }

    /// <summary>The range ends at hour 72, and Glooko may cut off there what it sends of a basal that runs on.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(789)]
    public async Task A_basal_that_reaches_the_end_of_the_range_keeps_its_stored_length(int milliseconds)
    {
        _end = _end.AddMilliseconds(milliseconds);
        _sent = (1, 7200);
        _feeds[GlookoConstants.ScheduledBasalsPath] = [94, 95];
        await SyncAsync(Api.V3, ranged: true);

        _sent = (1, 3600);
        await SyncAsync(Api.V3, ranged: true);

        (await BasalsAsync()).Should().Equal((94, 1, 3600), (95, 1, 7200));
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

    /// <remarks>
    ///     The temporary basal at 11:00 comes back with no rate and no duration, at the start of a scheduled one, so
    ///     it is left out of the batch. The one at 11:30 is gone from Glooko.
    /// </remarks>
    [Theory]
    [InlineData(Api.V2)]
    [InlineData(Api.V3)]
    [InlineData(Api.Ssv2)]
    public async Task A_record_left_out_for_a_known_one_keeps_its_stored_span_and_stops_no_other_delete(Api api)
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12];
        _feeds[GlookoConstants.TemporaryBasalsPath] = [10.5, 11, 11.5];
        await SyncAsync(api, ranged: true);

        _feeds[GlookoConstants.TemporaryBasalsPath] = [10.5];
        _unreadable[GlookoConstants.TemporaryBasalsPath] =
            api == Api.V3 ? new { x = Unix(11) } : new { timestamp = Wall(11) };
        (await SyncAsync(api, ranged: true)).Success.Should().BeTrue();

        string TemporaryId(double hour) => api == Api.V3
            ? GlookoTempBasalId.V3Temporary.Of(Unix(hour))
            : Id(GlookoTempBasalId.V2Temporary, hour);
        (await IdsAsync(deleted: true)).Should().Equal(TemporaryId(11.5));
        (await IdsAsync(deleted: false)).Should().HaveCount(5).And.Contain(TemporaryId(11));
    }

    /// <remarks>
    ///     Sydney is 11 hours ahead, so the second read asks from hour -13 and does not hold the span at -20, whose
    ///     stored time lies among the times of the spans it does hold.
    /// </remarks>
    [Theory]
    [InlineData(Api.V2)]
    [InlineData(Api.V3)]
    [InlineData(Api.Ssv2)]
    public async Task A_read_in_a_newly_known_zone_neither_deletes_nor_repeats_a_span_near_the_edge_of_its_window(Api api)
    {
        _feeds[GlookoConstants.TemporaryBasalsPath] = [-20, -12, 1, 70, 90];
        await SyncAsync(api, ranged: true);

        _profileZone = "Australia/Sydney";
        _feeds[GlookoConstants.TemporaryBasalsPath] = [-12, 1, 70, 90, 100];
        (await SyncAsync(api, ranged: true)).Success.Should().BeTrue();

        (await IdsAsync(deleted: true)).Should().BeEmpty();
        (await IdsAsync(deleted: false)).Should().HaveCount(6).And.OnlyHaveUniqueItems();
    }

    /// <remarks>Sydney is 11 hours ahead. The scheduled spans were stored as UTC, before the zone was known.</remarks>
    [Theory]
    [InlineData(Api.V2, true)]
    [InlineData(Api.V3, true)]
    [InlineData(Api.Ssv2, true)]
    [InlineData(Api.Ssv2, false)]
    public async Task A_read_in_a_newly_known_zone_moves_each_stored_span_to_its_start_in_that_zone(Api api, bool ranged)
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 12];
        await SyncAsync(api, ranged);
        (await StartsAsync()).Should().Equal(Midnight.AddHours(10), Midnight.AddHours(11), Midnight.AddHours(12));

        _profileZone = "Australia/Sydney";
        (await SyncAsync(api, ranged)).Success.Should().BeTrue();

        (await StartsAsync()).Should().Equal(Midnight.AddHours(-1), Midnight, Midnight.AddHours(1));
    }

    /// <remarks>Moving the spans that were read would leave the others at the hour before.</remarks>
    [Theory]
    [InlineData(Api.V2)]
    [InlineData(Api.Ssv2)]
    public async Task A_read_in_a_newly_known_zone_that_lost_a_basal_feed_moves_no_span_until_every_feed_answers(Api api)
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11];
        _feeds[GlookoConstants.TemporaryBasalsPath] = [12];
        await SyncAsync(api, ranged: true);

        _profileZone = "Australia/Sydney";
        _failing.Add(GlookoConstants.TemporaryBasalsPath);
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11, 13];
        (await SyncAsync(api, ranged: true)).Success.Should().BeFalse();
        (await StartsAsync()).Should().Equal(Midnight.AddHours(10), Midnight.AddHours(11), Midnight.AddHours(12));

        _failing.Clear();
        (await SyncAsync(api, ranged: true)).Success.Should().BeTrue();
        (await StartsAsync()).Should().Equal(
            Midnight.AddHours(-1), Midnight, Midnight.AddHours(1), Midnight.AddHours(2));
    }

    [Fact]
    public async Task A_cursor_sync_that_lost_a_basal_feed_moves_the_other_spans_after_a_day()
    {
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10, 11];
        _feeds[GlookoConstants.TemporaryBasalsPath] = [12];
        await SyncAsync(Api.Ssv2, ranged: true);

        _profileZone = "Australia/Sydney";
        _failing.Add(GlookoConstants.TemporaryBasalsPath);
        (await SyncAsync(Api.Ssv2, ranged: true)).Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
        (await StartsAsync()).Should().Equal(Midnight.AddHours(10), Midnight.AddHours(11), Midnight.AddHours(12));

        _clock.Advance(GlookoConstants.UnreadInsulinHold);
        (await SyncAsync(Api.Ssv2, ranged: true)).Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
        (await StartsAsync()).Should().Equal(Midnight.AddHours(-1), Midnight, Midnight.AddHours(12));
    }

    /// <remarks>
    ///     Sydney is 11 hours ahead and New York 5 behind. The account profile is refused at first, so the rows are
    ///     read in the profile zone, and then answers with another zone, which starts the zone history.
    /// </remarks>
    [Fact]
    public async Task An_account_zone_learned_later_moves_the_stored_basals_and_boluses_together()
    {
        const double bolusHour = 12;
        var mapped = new GlookoV4TreatmentMapper(
                DataSources.GlookoConnector, OneZoneGlookoTime.In("Australia/Sydney"), NullLogger.Instance)
            .MapV3Boluses(new GlookoV3GraphResponse
            {
                Series = new GlookoV3Series
                {
                    DeliveredBolus = [new GlookoV3BolusDataPoint { X = Unix(bolusHour), Y = 2.5 }],
                },
            }).boluses.Should().ContainSingle().Subject;
        (await _store.Publisher.PublishBolusesAsync(
            [new Bolus
            {
                LegacyId = mapped.LegacyId, Timestamp = mapped.Timestamp, Insulin = 2.5, DataSource = DataSources.GlookoConnector,
            }],
            DataSources.GlookoConnector, WriteOrigin.Backfill)).Should().BeTrue();

        _profileZone = "Australia/Sydney";
        _account = null;
        _boluses = [bolusHour];
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10];
        (await SyncAsync(Api.V3, ranged: true)).Success.Should().BeTrue();
        (await StartsAsync()).Should().Equal(Midnight.AddHours(-1));
        (await BolusesAsync()).Should().Equal(Midnight.AddHours(1));

        _account = """{"currentUser":{"meterUnits":"mgdl","timezone":"America/New_York"}}""";
        (await SyncAsync(Api.V3, ranged: true)).Success.Should().BeTrue();
        (await StartsAsync()).Should().Equal(Midnight.AddHours(15));
        (await BolusesAsync()).Should().Equal(Midnight.AddHours(17));
    }

    /// <remarks>The rows hold the programmed amount, as an older version stored it. A person deleted the second.</remarks>
    [Fact]
    public async Task A_corrected_zone_moves_the_row_of_a_bolus_that_is_left_out_and_changes_nothing_else_of_it()
    {
        double[] hours = [12, 13];
        var stored = new GlookoV4TreatmentMapper(
                DataSources.GlookoConnector, OneZoneGlookoTime.In("Australia/Sydney"), NullLogger.Instance)
            .MapV3Boluses(new GlookoV3GraphResponse
            {
                Series = new GlookoV3Series
                {
                    DeliveredBolus =
                    [
                        .. hours.Select(hour => new GlookoV3BolusDataPoint
                        {
                            X = Unix(hour), Data = new GlookoV3BolusData { DeliveredUnits = 6 },
                        }),
                    ],
                },
            }).boluses;
        stored.ForEach(bolus => bolus.DataSource = DataSources.GlookoConnector);
        (await _store.Publisher.PublishBolusesAsync(stored, DataSources.GlookoConnector, WriteOrigin.Backfill))
            .Should().BeTrue();
        var deletedId = stored[1].LegacyId;
        await _store.Context.Boluses.Where(row => row.LegacyId == deletedId)
            .ExecuteUpdateAsync(row => row
                .SetProperty(r => r.DeletedAt, Midnight.AddDays(1))
                .SetProperty(r => EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), true));

        _profileZone = "Australia/Sydney";
        _account = null;
        _boluses = hours;
        _bolusData = new { programmedUnits = 6.0 };
        _feeds[GlookoConstants.ScheduledBasalsPath] = [10];
        (await SyncAsync(Api.V3, ranged: true, SyncDataType.Boluses)).Success.Should().BeTrue();
        (await BolusesAsync()).Should().Equal(Midnight.AddHours(1));

        _account = """{"currentUser":{"meterUnits":"mgdl","timezone":"America/New_York"}}""";
        for (var run = 0; run < 2; run++)
        {
            (await SyncAsync(Api.V3, ranged: true, SyncDataType.Boluses)).Success.Should().BeTrue();

            var rows = await _store.Context.Boluses.IgnoreQueryFilters().AsNoTracking().ToListAsync();
            rows.Select(row => (row.LegacyId, row.Timestamp, row.Insulin, Deleted: row.DeletedAt != null))
                .Should().BeEquivalentTo(new[]
                {
                    (stored[0].LegacyId, Midnight.AddHours(17), 6.0, false),
                    (stored[1].LegacyId, Midnight.AddHours(2), 6.0, true),
                });
        }
    }

    private async Task<List<DateTime>> BolusesAsync() =>
        await _store.Context.Boluses.AsNoTracking().Select(b => b.Timestamp).ToListAsync();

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
