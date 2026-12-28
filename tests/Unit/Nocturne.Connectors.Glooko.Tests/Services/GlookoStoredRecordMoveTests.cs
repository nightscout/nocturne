using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// Which runs move the stored rows of a profile zone Glooko's times were not read in before, and in which order.
/// </summary>
public class GlookoStoredRecordMoveTests
{
    private static readonly DateTime Now = new(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime FullWalk = GlookoSyncHarness.DeclaredFullWalkStart(Now);

    private readonly InMemoryConnectorStateStore _state = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));
    private readonly StoringConnectorPublisher _store;
    private GlookoConnectorService _service;

    public GlookoStoredRecordMoveTests()
    {
        _store = new StoringConnectorPublisher(_state);
        _service = Service(new GlookoEndpointHandler(withBolusAndGlucose: true));
    }

    private GlookoConnectorService Service(HttpMessageHandler handler, StoringConnectorPublisher? store = null)
    {
        var history = new Mock<ITimezoneTimelineService>();
        history.Setup(h => h.GetTimelineAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var profile = new Mock<ITherapySettingsResolver>();
        profile.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Australia/Sydney");
        return new GlookoConnectorService(
            new HttpClient(handler),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            NullLogger<GlookoConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new StaticGlookoTokenProvider(_clock),
            _clock,
            store ?? _store,
            timezoneTimelineService: history.Object,
            endpointPause: TimeSpan.Zero,
            therapySettings: profile.Object);
    }

    private Task<SyncResult> SyncAsync(
        DateTime from, bool useV3Api = false, List<SyncDataType>? types = null, GlookoConnectorConfiguration? config = null) =>
        _service.SyncDataAsync(
            new SyncRequest { From = from, DataTypes = types ?? [] }, config ?? GlookoSyncHarness.Config(useV3Api),
            CancellationToken.None);

    private int Redated => _store.Redated.Values.Sum(records => records.Count);

    private IEnumerable<string> StoredTypes => _store.Stored.Keys.Select(key => key.Type).Distinct();

    [Fact]
    public async Task Every_run_moves_stored_rows_until_a_full_walk_succeeds()
    {
        (await SyncAsync(Now.AddDays(-1))).Success.Should().BeTrue();
        _store.Redated.Keys.Should().Contain([nameof(TempBasal), nameof(Bolus), nameof(CarbIntake)]);
        var afterTheShortRun = Redated;

        (await SyncAsync(FullWalk)).Success.Should().BeTrue();
        Redated.Should().BeGreaterThan(afterTheShortRun, "a short run is not a full walk");
        var afterTheWalk = Redated;

        (await SyncAsync(FullWalk)).Success.Should().BeTrue();
        Redated.Should().Be(afterTheWalk);
    }

    /// <summary>A run that left a type out, or stopped before today, leaves rows at the hour they had.</summary>
    [Fact]
    public async Task A_full_walk_counts_only_for_what_it_read()
    {
        (await SyncAsync(FullWalk, types: [SyncDataType.Boluses])).Success.Should().BeTrue();
        _state.Vendor.Should().NotContainKey(GlookoConstants.GlucoseWalkZonesKey);

        (await SyncAsync(FullWalk, types: [SyncDataType.Glucose])).Success.Should().BeTrue();
        _state.Vendor.Should().ContainKey(GlookoConstants.GlucoseWalkZonesKey);
        _state.Vendor.Remove(GlookoConstants.GlucoseWalkZonesKey);

        (await _service.SyncDataAsync(
            new SyncRequest { From = FullWalk, To = Now.AddMonths(-3) }, GlookoSyncHarness.Config(useV3Api: false),
            CancellationToken.None)).Success.Should().BeTrue();
        _state.Vendor.Should().NotContainKey(GlookoConstants.GlucoseWalkZonesKey);

        _state.Vendor.Should().NotContainKey(GlookoConstants.RecordWalkZonesKey);
    }

    [Fact]
    public async Task The_newest_rows_are_moved_first()
    {
        await SyncAsync(FullWalk);

        var starts = _store.Redated[nameof(TempBasal)].Cast<TempBasal>().Select(span => span.StartTimestamp).ToList();
        starts[0].Should().BeAfter(Now.AddDays(-15));
        starts[^1].Should().BeBefore(Now.AddDays(-100));
    }

    /// <summary>IOB reads boluses and basals together, so a reader must not find them on two clocks.</summary>
    [Fact]
    public async Task A_run_that_cannot_move_the_stored_basals_stores_no_insulin()
    {
        _store.FailRedates = true;
        (await SyncAsync(FullWalk)).Success.Should().BeFalse();

        _store.Redated.Should().ContainKey(nameof(TempBasal)).And.NotContainKey(nameof(Bolus));
        StoredTypes.Should().NotContain([nameof(Bolus), nameof(TempBasal)]);
        _store.Redated[nameof(TempBasal)].Should().NotBeEmpty();

        _store.FailRedates = false;
        (await SyncAsync(FullWalk)).Success.Should().BeTrue();

        StoredTypes.Should().Contain([nameof(Bolus), nameof(TempBasal)]);
    }

    [Fact]
    public async Task A_run_that_cannot_move_the_stored_pen_basals_stores_no_insulin()
    {
        _service = Service(new GlookoEndpointHandler(withBolusAndGlucose: true, v3PenAmounts: "\"value\":5"));
        _store.RefusesRedate = records => records.OfType<BasalInjection>().Any();

        var result = await SyncAsync(Now.AddDays(-3), useV3Api: true);

        result.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
        _store.Redated.Should().ContainKey(nameof(BasalInjection));
        StoredTypes.Should().NotContain([nameof(Bolus), nameof(BasalInjection), nameof(TempBasal)]);
    }

    [Theory]
    [InlineData(SyncDataType.Boluses, true)]
    [InlineData(SyncDataType.TempBasals, true)]
    [InlineData(SyncDataType.BasalInjections, true)]
    [InlineData(SyncDataType.Glucose, false)]
    public async Task Insulin_that_is_held_back_is_reported_to_a_run_that_syncs_insulin_and_to_no_other(SyncDataType type, bool reported)
    {
        _store.FailRedates = true;

        var result = await SyncAsync(Now.AddDays(-3), types: [type]);

        result.Success.Should().Be(!reported);
        result.Reason.Should().Be(reported ? ConnectorSyncReason.GlookoInsulinHeld : null);
    }

    /// <summary>Insulin that silently stops arriving does more harm than old rows at the hour they had.</summary>
    [Theory]
    [InlineData(false, "suspended basals")]
    [InlineData(true, "lgsPlgs")]
    public async Task A_basal_feed_that_never_answers_keeps_insulin_out_for_a_day_at_most(bool useV3Api, string feed)
    {
        _service = Service(new GlookoEndpointHandler(
            withBolusAndGlucose: true,
            failingPaths: useV3Api ? [] : [GlookoConstants.SuspendBasalsPath],
            withoutLgsPlgs: useV3Api));

        var held = await SyncAsync(FullWalk, useV3Api);

        held.Success.Should().BeFalse();
        held.Errors.Should().ContainSingle(error => error.StartsWith("Insulin from Glooko is not arriving."))
            .Which.Should().Contain(feed).And.Contain("2026-07-21 10:00 UTC");
        held.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
        StoredTypes.Should().NotContain([nameof(Bolus), nameof(TempBasal)]);

        _clock.Advance(GlookoConstants.UnreadInsulinHold);
        var released = await SyncAsync(FullWalk, useV3Api);

        released.Errors.Should().NotContain(error => error.Contains("not arriving"));
        released.Reason.Should().NotBe(ConnectorSyncReason.GlookoInsulinHeld);
        StoredTypes.Should().Contain(nameof(Bolus));
        _store.Redated.Should().ContainKey(nameof(Bolus));
        _state.Vendor.Should().NotContainKey(GlookoConstants.RecordWalkZonesKey);
    }

    [Fact]
    public async Task A_missing_V3_basal_series_keeps_basals_out_of_a_run_that_syncs_only_them()
    {
        _service = Service(new GlookoEndpointHandler(withBolusAndGlucose: true, withoutLgsPlgs: true));

        var result = await SyncAsync(Now.AddDays(-3), useV3Api: true, types: [SyncDataType.TempBasals]);

        result.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
        StoredTypes.Should().NotContain(nameof(TempBasal));
    }

    [Fact]
    public async Task A_basal_feed_that_answers_after_the_limit_still_moves_its_stored_rows()
    {
        HashSet<string> failing = [GlookoConstants.SuspendBasalsPath];
        _service = Service(new GlookoEndpointHandler(withBolusAndGlucose: true, failingPaths: failing));
        await SyncAsync(FullWalk);
        _clock.Advance(GlookoConstants.UnreadInsulinHold);
        await SyncAsync(FullWalk);
        var withoutTheFeed = _store.Redated[nameof(TempBasal)].Count;

        failing.Clear();
        (await SyncAsync(FullWalk)).Success.Should().BeTrue();

        (_store.Redated[nameof(TempBasal)].Count - withoutTheFeed).Should().BeGreaterThan(withoutTheFeed);
        _state.Vendor.Should().ContainKey(GlookoConstants.RecordWalkZonesKey);
    }

    [Fact]
    public async Task A_feed_whose_type_is_not_synced_keeps_no_insulin_out()
    {
        _service = Service(new GlookoEndpointHandler(
            withBolusAndGlucose: true, failingPaths: [GlookoConstants.SuspendBasalsPath]));

        (await SyncAsync(FullWalk, types: [SyncDataType.Boluses])).Success.Should().BeTrue();

        StoredTypes.Should().Contain(nameof(Bolus));
    }

    [Fact]
    public async Task A_feed_whose_types_are_switched_off_does_not_repeat_the_walk()
    {
        _service = Service(new GlookoEndpointHandler(
            withBolusAndGlucose: true, failingPaths: [GlookoConstants.SuspendBasalsPath]));
        var config = GlookoSyncHarness.Config(useV3Api: false);
        config.SyncTempBasals = config.SyncStateSpans = false;

        (await SyncAsync(FullWalk, config: config)).Success.Should().BeTrue();

        _state.Vendor.Should().ContainKey(GlookoConstants.RecordWalkZonesKey);
    }

    [Fact]
    public async Task A_later_chunk_that_fails_does_not_hide_that_insulin_is_missing()
    {
        HashSet<string> failing = [];
        _service = Service(new GlookoEndpointHandler(withBolusAndGlucose: true, failingPaths: failing));
        _store.RefusesRedate = records =>
        {
            failing.Add(GlookoConstants.V3GraphDataPath);
            return records.OfType<TempBasal>().Any();
        };

        var result = await SyncAsync(FullWalk, useV3Api: true);

        result.Errors.Should().Contain(error => error.StartsWith("Chunk 2/"));
        result.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
    }

    [Fact]
    public async Task A_chunk_the_store_does_not_move_keeps_only_its_own_insulin_out()
    {
        _store.RefusesRedate = records => records.OfType<TempBasal>().Any(span => span.StartTimestamp > Now.AddDays(-15));

        var result = await SyncAsync(FullWalk);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(error => error.StartsWith("Insulin from Glooko is not arriving."))
            .Which.Should().Contain("database");
        result.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
        _store.Stored.Values.OfType<Bolus>().Should().NotBeEmpty()
            .And.OnlyContain(bolus => bolus.Timestamp < Now.AddDays(-15));
        _state.Vendor.Should().NotContainKey(GlookoConstants.RecordWalkZonesKey);
    }

    /// <summary>The newest chunk is read first, and the feed answers from the second one on.</summary>
    [Fact]
    public async Task A_feed_that_fails_for_one_chunk_keeps_only_the_insulin_of_that_chunk_out()
    {
        HashSet<string> failing = [GlookoConstants.SuspendBasalsPath];
        _service = Service(new GlookoEndpointHandler(
            recordsPerWindow: window =>
            {
                if (window == 1)
                    failing.Clear();
                return 1;
            },
            withBolusAndGlucose: true, failingPaths: failing));

        (await SyncAsync(FullWalk)).Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);

        _store.Stored.Values.OfType<Bolus>().Should().NotBeEmpty()
            .And.OnlyContain(bolus => bolus.Timestamp < Now.AddDays(-15));
    }

    /// <summary>The V2 boluses are deleted at Glooko, and the V3 ones have only a programmed amount.</summary>
    private static GlookoEndpointHandler LeftOutBoluses() => new(
        withBolusAndGlucose: true,
        v2BolusInsulin: "2.5,\"softDeleted\":true",
        v3BolusAmounts: "\"programmedUnits\":6.0");

    /// <summary>What the boluses of <see cref="LeftOutBoluses"/> were stored as.</summary>
    private async Task<StoringConnectorPublisher> StoredEarlierAsync(bool useV3Api)
    {
        var earlier = new StoringConnectorPublisher();
        _service = Service(
            new GlookoEndpointHandler(withBolusAndGlucose: true, v3BolusAmounts: "\"deliveredUnits\":6.0"), earlier);
        await SyncAsync(FullWalk, useV3Api);
        return earlier;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_stored_rows_of_a_bolus_that_is_left_out_move_and_no_bolus_is_stored(bool useV3Api)
    {
        var earlier = await StoredEarlierAsync(useV3Api);
        _service = Service(LeftOutBoluses());

        (await SyncAsync(FullWalk, useV3Api)).Success.Should().BeTrue();

        var boluses = earlier.Stored.Values.OfType<Bolus>().ToList();
        boluses.Should().NotBeEmpty();
        _store.Redated[nameof(Bolus)].Cast<Bolus>().Select(bolus => (bolus.LegacyId, bolus.Timestamp))
            .Should().BeEquivalentTo(boluses.Select(bolus => (bolus.LegacyId, bolus.Timestamp)));
        _store.Redated[nameof(CarbIntake)].Cast<CarbIntake>().Select(carb => carb.LegacyId)
            .Should().Contain(earlier.Stored.Values.OfType<CarbIntake>().Select(carb => carb.LegacyId));
        StoredTypes.Should().NotContain(nameof(Bolus));
        _store.TempBasalPublishes.SelectMany(publish => publish.LegacyIds)
            .Should().NotIntersectWith(boluses.Select(bolus => bolus.LegacyId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extended_boluses_read_by_cursor_move_before_they_are_stored(bool refused)
    {
        _service = Service(new FakeHttpHandler(request => FakeHttpHandler.Json(
            request.RequestUri!.AbsolutePath == GlookoConstants.Ssv2ExtendedBolusesPath
                ? """
                  {"extendedBoluses":[{"guid":"e-1","pumpTimestamp":"2026-07-10T12:00:00.000Z","timestamp":"2026-07-10T12:00:00.000Z",
                  "insulinDelivered":3.0,"extendedDelivery":3.0,"extendedBolusDuration":60}],
                  "lastPage":true,"lastUpdatedAt":"2026-07-10T13:00:00.000Z","lastGuid":"e-1"}
                  """
                : """{"lastPage":true}""")));
        _store.RefusesRedate = records => refused && records.OfType<Bolus>().Any();
        var config = GlookoSyncHarness.Config(useV3Api: false);
        config.UseSsv2Sync = true;

        var result = await _service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses] }, config, CancellationToken.None);

        _store.Redated[nameof(Bolus)].Cast<Bolus>().Should().OnlyContain(bolus => bolus.LegacyId == "glooko_extended_bolus_e-1");
        if (refused)
        {
            result.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
            StoredTypes.Should().NotContain(nameof(Bolus));
            _state.Vendor.Should().NotContainKey(GlookoConstants.Ssv2ExtendedBolusesPath);
        }
        else
        {
            result.Reason.Should().NotBe(ConnectorSyncReason.GlookoInsulinHeld);
            StoredTypes.Should().Contain(nameof(Bolus));
        }
    }

    /// <summary>The other insulin of the run is stored by then, so nothing of it is held back and no error says so.</summary>
    [Fact]
    public async Task An_extended_bolus_feed_that_fails_holds_no_insulin_and_leaves_the_zones_unwalked()
    {
        _service = Service(new FakeHttpHandler(request =>
            request.RequestUri!.AbsolutePath switch
            {
                GlookoConstants.Ssv2ExtendedBolusesPath => FakeHttpHandler.Json("not json"),
                GlookoConstants.NormalBolusesPath => FakeHttpHandler.Json("""
                    {"normalBoluses":[{"guid":"n-1","pumpTimestamp":"2026-07-10T12:00:00.000Z","timestamp":"2026-07-10T12:00:00.000Z",
                    "insulinDelivered":2.5}],"lastPage":true,"lastUpdatedAt":"2026-07-10T13:00:00.000Z","lastGuid":"n-1"}
                    """),
                _ => FakeHttpHandler.Json("""{"lastPage":true}"""),
            }));
        var config = GlookoSyncHarness.Config(useV3Api: false);
        config.UseSsv2Sync = true;

        var result = await _service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses] }, config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().NotBe(ConnectorSyncReason.GlookoInsulinHeld);
        result.Errors.Should().NotContain(error => error.Contains("not arriving"));
        StoredTypes.Should().Contain(nameof(Bolus));
        _state.Vendor.Should().NotContainKey(GlookoConstants.Ssv2ReadZonesKey);
    }

    /// <summary>The boluses move before the carbs do, so the first run has moved them when it fails.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_that_fails_after_the_move_gives_the_same_times_again_and_a_recorded_walk_gives_none(bool useV3Api)
    {
        _service = Service(LeftOutBoluses());
        _store.RefusesRedate = records => records.OfType<CarbIntake>().Any();
        (await SyncAsync(FullWalk, useV3Api)).Success.Should().BeFalse();
        var first = MovedBoluses();
        first.Should().NotBeEmpty();
        _state.Vendor.Should().NotContainKey(GlookoConstants.RecordWalkZonesKey);

        _store.RefusesRedate = null;
        (await SyncAsync(FullWalk, useV3Api)).Success.Should().BeTrue();
        var both = MovedBoluses();
        both.Should().HaveCount(first.Count * 2);
        both.Distinct().Should().BeEquivalentTo(first);

        (await SyncAsync(FullWalk, useV3Api)).Success.Should().BeTrue();
        MovedBoluses().Should().HaveCount(both.Count);

        List<(string?, DateTime)> MovedBoluses() =>
            [.. _store.Redated[nameof(Bolus)].Cast<Bolus>().Select(bolus => (bolus.LegacyId, bolus.Timestamp))];
    }

    /// <summary>The window holds a basal and a bolus every hour for 11 days.</summary>
    [Fact]
    public async Task A_bolus_move_that_fails_has_moved_only_the_basals_of_the_last_48_hours()
    {
        _service = Service(new GlookoEndpointHandler(recordsPerWindow: _ => 264, withBolusAndGlucose: true));
        _store.RefusesRedate = records => records.OfType<Bolus>().Any();

        (await SyncAsync(Now.AddDays(-10))).Success.Should().BeFalse();

        _store.Redated[nameof(TempBasal)].Cast<TempBasal>().Should().NotBeEmpty()
            .And.OnlyContain(span => span.StartTimestamp >= Now.AddHours(-48));
        _store.Redated[nameof(Bolus)].Cast<Bolus>().Should().NotBeEmpty()
            .And.OnlyContain(bolus => bolus.Timestamp >= Now.AddHours(-48));
        StoredTypes.Should().NotContain([nameof(Bolus), nameof(TempBasal)]);
    }
}
