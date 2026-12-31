using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Contracts.V4;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using GlookoSsv2Cursor = Nocturne.Connectors.Glooko.Models.GlookoSsv2Cursor;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// Exercises the SSV2 cursor-pagination loop and per-resource isolation through the public
/// <see cref="GlookoConnectorService.SyncDataAsync"/> entry point (with <c>UseSsv2Sync</c> on).
/// </summary>
public class GlookoSsv2SyncTests
{
    private const string Epoch = "1970-01-01T00:00:00.000Z";
    private const string ZeroGuid = "00000000-0000-0000-0000-000000000000";

    [Fact]
    public async Task Ssv2_PaginatesUntilLastPage_AndPersistsFinalCursor()
    {
        var publishedGlucose = new List<SensorGlucose>();
        var cursorStore = new InMemoryConnectorStateStore();
        var handler = new RoutingHandler(path =>
        {
            if (path.Contains("/api/v2/cgm/egvs"))
            {
                var cursor = QueryValue(path, "lastUpdatedAt");
                return cursor switch
                {
                    Epoch => EgvPage(["e1", "e2"], "2026-06-01T00:00:00.000Z", "g1", lastPage: false),
                    "2026-06-01T00:00:00.000Z" => EgvPage(["e3", "e4"], "2026-06-02T00:00:00.000Z", "g2", lastPage: false),
                    "2026-06-02T00:00:00.000Z" => EgvPage(["e5"], "2026-06-03T00:00:00.000Z", "g3", lastPage: true),
                    _ => Json("{\"egvs\":[],\"lastPage\":true}"),
                };
            }
            return Json("{\"lastPage\":true}"); // all other resources: empty single page
        });

        var service = BuildService(handler, cursorStore, CapturePublisher(publishedGlucose));
        var result = await service.SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None);

        result.Success.Should().BeTrue();
        // Three pages requested, each resuming from the prior page's cursor.
        handler.EgvsCursors.Should().Equal(Epoch, "2026-06-01T00:00:00.000Z", "2026-06-02T00:00:00.000Z");
        publishedGlucose.Should().HaveCount(5, "all records across all pages should be ingested");
        // Final advanced cursor persisted exactly once.
        cursorStore.Vendor.Should().ContainKey("/api/v2/cgm/egvs")
            .WhoseValue.Deserialize<GlookoSsv2Cursor>().Should().Be(new GlookoSsv2Cursor("2026-06-03T00:00:00.000Z", "g3"));
    }

    /// <summary>A bulk upload gives many records one update time, so only the guid tells the pages apart.</summary>
    [Fact]
    public async Task Ssv2_ReadsOnAfterTheLastRecordOfAPage_AndKeepsTheLastRecordItWasNamed()
    {
        const string upload = "2026-06-01T00:00:00.000Z";
        var published = new List<SensorGlucose>();
        var state = new InMemoryConnectorStateStore();
        var handler = new RoutingHandler(path => !path.Contains("/api/v2/cgm/egvs") ? Json("{\"lastPage\":true}")
            : QueryValue(path, "lastGuid") switch
            {
                ZeroGuid => EgvPage(["e1"], upload, "g500", lastPage: false),
                "g500" => EgvPage(["e2"], upload, "g900", lastPage: false),
                _ => Json("{\"egvs\":[{\"guid\":\"e3\",\"displayTime\":\"2026-06-01T09:00:00.000Z\",\"glucoseValue\":10000}],\"lastPage\":true}"),
            });

        await BuildService(handler, state, CapturePublisher(published)).SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None);

        published.Select(g => g.LegacyId).Should().Equal("glooko_egv_e1", "glooko_egv_e2", "glooko_egv_e3");
        state.Vendor["/api/v2/cgm/egvs"].Deserialize<GlookoSsv2Cursor>().Should().Be(new GlookoSsv2Cursor(upload, "g900"));
    }

    /// <summary>
    /// A purge that allows re-import clears both state slots, so the next sync reads the feed from
    /// the start rather than from the cursor the purged records were read to.
    /// </summary>
    [Fact]
    public async Task Ssv2_AfterAPurgeAllowingReimport_ReadsEachFeedFromTheEpoch()
    {
        var state = new InMemoryConnectorStateStore();
        var handler = new RoutingHandler(path => path.Contains("/api/v2/cgm/egvs")
            ? EgvPage(["e1"], "2026-06-03T00:00:00.000Z", "g3", lastPage: true)
            : Json("{\"lastPage\":true}"));

        (await BuildService(handler, new StoringConnectorPublisher(state)).SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None))
            .Success.Should().BeTrue();
        state.Vendor.Should().ContainKey("/api/v2/cgm/egvs");
        await state.ClearAsync("glooko-connector", ConnectorStateSlots.Resume | ConnectorStateSlots.Vendor);
        (await BuildService(handler, new StoringConnectorPublisher(state)).SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None))
            .Success.Should().BeTrue();

        handler.EgvsCursors.Should().Equal(Epoch, Epoch);
    }

    [Fact]
    public async Task Ssv2_SecondSyncOfTheSameFeedAfterTheCursorIsLost_StoresNoNewRow()
    {
        var store = new StoringConnectorPublisher();
        var handler = new RoutingHandler(path => path.Contains("/api/v2/cgm/egvs")
            ? EgvPage(["e1", "e2", "e3"], "2026-06-03T00:00:00.000Z", "g3", lastPage: true)
            : Json("{\"lastPage\":true}"));

        (await BuildService(handler, store)
            .SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None)).Success.Should().BeTrue();
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        ((InMemoryConnectorStateStore)store.State).Vendor.Clear();
        (await BuildService(handler, store)
            .SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None)).Success.Should().BeTrue();

        stored.Should().HaveCount(3).And.OnlyContain(k => k.Type == nameof(SensorGlucose));
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(o => o.Key, o => o.Value * 2));
        store.Unkeyed.Should().BeEmpty();
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    [Fact]
    public async Task Ssv2_WhenCursorDoesNotAdvance_StopsInsteadOfLoopingAndSaysThatRecordsAreMissing()
    {
        var cursorStore = new InMemoryConnectorStateStore();
        // Always returns a full, non-last page whose cursor equals the request cursor → must not loop.
        var handler = new RoutingHandler(path =>
            path.Contains("/api/v2/cgm/egvs")
                ? EgvPage(["e1"], Epoch, ZeroGuid, lastPage: false)
                : Json("{\"lastPage\":true}"));

        var service = BuildService(handler, cursorStore, CapturePublisher(new List<SensorGlucose>()));
        var result = await service.SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().Equal("Glooko sent only a part of Glucose");
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(1);
        handler.EgvsCursors.Should().ContainSingle("the loop guard must stop after one non-advancing page");
        cursorStore.Vendor.Should().NotContainKey("/api/v2/cgm/egvs", "a cursor that never moved must not be persisted");
    }

    /// <summary>An answer that says nothing of pages is cut off only when it is as long as a page.</summary>
    [Theory]
    [InlineData(GlookoConstants.Ssv2PageSize - 1, true)]
    [InlineData(GlookoConstants.Ssv2PageSize, false)]
    public async Task Ssv2_AnAnswerWithoutPageFields_IsWholeWhenItIsShorterThanAPage(int records, bool success)
    {
        var egvs = string.Join(",", Enumerable.Range(0, records).Select(i =>
            $"{{\"displayTime\":\"2026-06-01T08:00:00.000Z\",\"glucoseValue\":10000,\"guid\":\"e{i}\"}}"));
        var handler = new RoutingHandler(path => Json(
            path.Contains("/api/v2/cgm/egvs") ? $"{{\"egvs\":[{egvs}]}}" : "{\"lastPage\":true}"));

        var result = await BuildService(handler, new InMemoryConnectorStateStore(), CapturePublisher([]))
            .SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None);

        result.Success.Should().Be(success);
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(records);
    }

    /// <summary>The next incremental run reads on from the stored cursor. A range read stores none, so its rest is lost.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Ssv2_AReadThatStopsAtThePageCap_IsReportedOnlyForARange(bool range, bool success)
    {
        var page = 0;
        var handler = new RoutingHandler(path => path.Contains("/api/v2/cgm/egvs")
            ? EgvPage(["e1"], $"c{page++}", "g", lastPage: false)
            : Json("{\"lastPage\":true}"));
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose], To = range ? DateTime.UtcNow : null };

        var result = await BuildService(handler, new InMemoryConnectorStateStore(), CapturePublisher([]))
            .SyncDataAsync(request, Config(), CancellationToken.None);

        page.Should().Be(GlookoConstants.Ssv2MaxPages);
        result.Success.Should().Be(success);
        result.Errors.Should().Equal(success ? [] : ["Glooko sent only a part of Glucose"]);
    }

    [Fact]
    public async Task Ssv2_OneResourceFailing_DoesNotAbortTheRest()
    {
        var publishedGlucose = new List<SensorGlucose>();
        var handler = new RoutingHandler(path =>
        {
            if (path.Contains("/api/v2/cgm/egvs"))
                return EgvPage(["e1", "e2"], "2026-06-03T00:00:00.000Z", "g1", lastPage: true);
            if (path.Contains("/api/v2/pumps/normal_boluses"))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError); // one feed is broken
            return Json("{\"lastPage\":true}");
        });

        var service = BuildService(handler, new InMemoryConnectorStateStore(), CapturePublisher(publishedGlucose));
        var result = await service.SyncDataAsync(AllTypesRequest(), Config(), CancellationToken.None);

        result.Success.Should().BeFalse("a skipped feed is a failed fetch, as it is on the windowed path");
        result.Errors.Should().Contain("Failed to fetch Boluses");
        publishedGlucose.Should().HaveCount(2, "glucose still imports despite the bolus feed failing");
        handler.RequestedPaths.Should().Contain(p => p.Contains("/api/v2/foods"),
            "resources after the failing one must still be fetched");
    }

    [Fact]
    public async Task Ssv2_FeedTimesOutOnEveryAttempt_IsReportedAndKeepsItsCursorAndTheRestOfThePass()
    {
        var publishedGlucose = new List<SensorGlucose>();
        var cursorStore = new InMemoryConnectorStateStore();
        var handler = new RoutingHandler(path =>
        {
            if (path.Contains("/api/v2/cgm/egvs"))
                return EgvPage(["e1", "e2"], "2026-06-03T00:00:00.000Z", "g1", lastPage: true);
            if (path.Contains("/api/v2/notes"))
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
            return Json("{\"lastPage\":true}");
        });

        var result = await BuildService(handler, cursorStore, CapturePublisher(publishedGlucose))
            .SyncDataAsync(new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.Notes] },
                Config(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Be("Failed to fetch Notes");
        publishedGlucose.Should().HaveCount(2);
        cursorStore.Vendor.Should().ContainKey("/api/v2/cgm/egvs");
        cursorStore.Vendor.Should().NotContainKey("/api/v2/notes");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ssv2_AFailureReadingTheStoredCursor_IsNotTakenForAFailureOfTheFeed(bool storeDown)
    {
        Exception failure = storeDown
            ? new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException())
            : new InvalidOperationException("a second operation was started on this context");
        var handler = new RoutingHandler(_ => Json("{\"lastPage\":true}"));
        var service = BuildService(handler, new InMemoryConnectorStateStore { BeforeRead = _ => throw failure },
            CapturePublisher([]));

        var result = await service.SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Be(failure.Message);
        handler.RequestedPaths.Should().BeEmpty("nothing is fetched under a cursor that could not be read");
    }

    [Fact]
    public async Task Ssv2_AMalformedEgv_IsDroppedWithAWarning_AndTheOtherEgvsAndFeedsStillLand()
    {
        var published = new List<SensorGlucose>();
        var log = new ListLogger<GlookoConnectorService>();
        var handler = new RoutingHandler(path => path.Contains("/api/v2/cgm/egvs")
            ? Json("{\"egvs\":["
                + "{\"displayTime\":\"0001-01-01T00:00:00.000Z\",\"glucoseValue\":10000,\"guid\":\"bad\"},"
                + "{\"displayTime\":\"2026-06-02T08:00:00.000Z\",\"glucoseValue\":10000,\"guid\":\"good\"}"
                + "],\"lastPage\":true,\"lastUpdatedAt\":\"2026-06-03T00:00:00.000Z\",\"lastGuid\":\"g2\"}")
            : Json("{\"lastPage\":true}"));
        var config = Config();
        config.TimezoneOffset = 5;
        var cursorStore = new InMemoryConnectorStateStore();

        var result = await BuildService(handler, cursorStore, CapturePublisher(published), log)
            .SyncDataAsync(AllTypesRequest(), config, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        published.Should().ContainSingle().Which.LegacyId.Should().EndWith("good");
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("Skipped malformed SSV2 egv bad"))
            .Which.Exception.Should().BeAssignableTo<ArgumentException>();
        handler.RequestedPaths.Should().Contain(p => p.Contains("/api/v2/foods"),
            "the feeds after egvs must still be fetched");
        cursorStore.Vendor.Should().ContainKey("/api/v2/cgm/egvs");
    }

    [Fact]
    public async Task Ssv2_AnUnreadableFeedPage_IsStillReportedAsAFailureOfTheFeed()
    {
        var handler = new RoutingHandler(path => path.Contains("/api/v2/cgm/egvs")
            ? Json("{\"egvs\":[")
            : Json("{\"lastPage\":true}"));

        var result = await BuildService(handler, new InMemoryConnectorStateStore(), CapturePublisher([]))
            .SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain("Failed to fetch Glucose");
        result.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
    }

    [Fact]
    public async Task Ssv2_InjectionBasalsFeed_WhileOnlyBolusesRequested_IsNotRead()
    {
        var handler = new RoutingHandler(path =>
        {
            if (path.Contains("/api/v2/pumps/injection_basals"))
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
            return Json("{\"lastPage\":true}");
        });

        var result = await BuildService(handler, new InMemoryConnectorStateStore(), CapturePublisher(new List<SensorGlucose>()))
            .SyncDataAsync(new SyncRequest { DataTypes = [SyncDataType.Boluses] }, Config(), CancellationToken.None);

        handler.RequestedPaths.Should().Contain(p => p.Contains("/api/v2/pumps/injection_boluses"));
        handler.RequestedPaths.Should().NotContain(p => p.Contains("/api/v2/pumps/injection_basals"));
        result.Success.Should().BeTrue("a feed whose records belong to an inactive type must not fail the sync");
        result.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("injection_basals", "injectionBasals", "{}", 0, 1)]
    [InlineData("injection_boluses", "injectionBoluses", "{}", 1, 0)]
    [InlineData("insulin_events", "insulinEvents", "{\"insulin_type\":\"long_acting\"}", 0, 1)]
    [InlineData("insulin_events", "insulinEvents", "{\"insulin_type\":\"fast_acting\"}", 1, 0)]
    [InlineData("extended_boluses", "extendedBoluses", "{}", 1, 0)]
    [InlineData("extended_boluses", "extendedBoluses", "{\"insulinDelivered\":0}", 0, 0)]
    public async Task Ssv2_ADoseWithNoAmount_IsCountedUnderItsType(
        string path, string property, string dose, int asBolus, int asBasal)
    {
        (await CountAsync(SyncDataType.Boluses)).Should().Be(asBolus);
        (await CountAsync(SyncDataType.BasalInjections)).Should().Be(asBasal);

        async Task<int> CountAsync(SyncDataType type)
        {
            var config = Config();
            config.SyncBasalInjections = true;
            var handler = new RoutingHandler(requested => Json(requested.Contains($"/{path}")
                ? $"{{\"{property}\":[{dose}],\"lastPage\":true}}"
                : "{\"lastPage\":true}"));

            var result = await BuildService(handler, new StoringConnectorPublisher())
                .SyncDataAsync(new SyncRequest { DataTypes = [type] }, config, CancellationToken.None);

            result.Success.Should().BeTrue();
            return result.DosesUnreadable;
        }
    }

    [Theory]
    [InlineData("injection_basals", "injectionBasals", "pumpTimestamp", null, "glooko_injection_basal_d1", true)]
    [InlineData("injection_boluses", "injectionBoluses", "pumpTimestamp", null, "glooko_injection_bolus_d1", false)]
    [InlineData("insulin_events", "insulinEvents", "display_time", "long_acting", "glooko_insulin_event_basal_d1", true)]
    [InlineData("insulin_events", "insulinEvents", "display_time", "fast_acting", "glooko_insulin_event_bolus_d1", false)]
    [InlineData("extended_boluses", "extendedBoluses", "pumpTimestamp", null, "glooko_extended_bolus_d1", false)]
    public async Task Ssv2_ARecorrection_MovesTheRowOfADoseWithNoAmount_WhenItsGuidNamesIt(
        string path, string property, string time, string? insulinType, string legacyId, bool basal)
    {
        var named = $"{{\"guid\":\"d1\",\"{time}\":\"2026-06-01T08:00:00.000Z\",\"insulin_type\":\"{insulinType}\"}}";
        var unnamed = named.Replace("\"guid\":\"d1\",", "");
        var deleted = named.Replace("d1", "d2").Replace("{", "{\"softDeleted\":true,\"soft_deleted\":true,");
        var store = new StoringConnectorPublisher();

        var moved = await RecorrectAsync(store, [named, unnamed, deleted]);

        moved.Success.Should().BeTrue();
        (moved.DosesUnreadable, moved.DosesRedated).Should().Be((2, 1));
        var row = store.Redated[basal ? nameof(BasalInjection) : nameof(Bolus)].Cast<IV4Record>().Should().ContainSingle().Subject;
        (row.LegacyId, row.Timestamp).Should().Be((legacyId, new DateTime(2026, 6, 1, 3, 0, 0, DateTimeKind.Utc)));
        store.Stored.Should().BeEmpty("no amount is known to store");

        var refused = await RecorrectAsync(new StoringConnectorPublisher { RefusesRedate = _ => true }, [named]);
        refused.Success.Should().BeFalse();
        refused.DosesRedated.Should().Be(0);

        (await RecorrectAsync(new StoringConnectorPublisher(), [named], basal ? SyncDataType.Boluses : SyncDataType.BasalInjections))
            .DosesRedated.Should().Be(0, "the run does not sync the type of the dose, and does not count it as unreadable");

        var ordinary = new StoringConnectorPublisher();
        (await SyncAsync(ordinary, [named], new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.BasalInjections] }))
            .DosesRedated.Should().Be(0);
        ordinary.Redated.Should().BeEmpty();

        Task<SyncResult> RecorrectAsync(StoringConnectorPublisher into, string[] doses, params SyncDataType[] types)
        {
            var request = SyncRequest.Recorrection(new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.UtcNow);
            request.DataTypes = [.. types];
            return SyncAsync(into, doses, request);
        }

        Task<SyncResult> SyncAsync(StoringConnectorPublisher into, string[] doses, SyncRequest request)
        {
            var config = Config();
            config.SyncBasalInjections = true;
            config.TimezoneOffset = 5;
            var handler = new RoutingHandler(requested => Json(requested.Contains($"/{path}")
                ? $"{{\"{property}\":[{string.Join(',', doses)}],\"lastPage\":true}}"
                : "{\"lastPage\":true}"));
            return BuildService(handler, into).SyncDataAsync(request, config, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("injection_basals", "injectionBasals", "\"timestamp\":\"2026-06-03T00:00:00.000Z\"", "softDeleted")]
    [InlineData("injection_boluses", "injectionBoluses", "\"timestamp\":\"2026-06-03T00:00:00.000Z\"", "softDeleted")]
    [InlineData("insulin_events", "insulinEvents", "\"insulin_type\":\"fast_acting\"", "soft_deleted")]
    [InlineData("extended_boluses", "extendedBoluses", "\"timestamp\":\"2026-06-03T00:00:00.000Z\"", "softDeleted")]
    public async Task Ssv2_ADoseWithNoAmount_StandsUntilGlookoDeletesIt(
        string path, string property, string dose, string deletedField)
    {
        var store = new StoringConnectorPublisher();

        (await SyncAsync(deleted: false)).Should().Be(1);
        store.Unread.Standing.Should().ContainSingle();

        (await SyncAsync(deleted: true)).Should().Be(0);
        store.Unread.Standing.Should().BeEmpty();

        async Task<int> SyncAsync(bool deleted)
        {
            var config = Config();
            config.SyncBasalInjections = true;
            var record = $"{{\"guid\":\"dose-1\",{dose},\"{deletedField}\":{(deleted ? "true" : "false")}}}";
            var handler = new RoutingHandler(requested => Json(requested.Contains($"/{path}")
                ? $"{{\"{property}\":[{record}],\"lastPage\":true}}"
                : "{\"lastPage\":true}"));

            var result = await BuildService(handler, store).SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.BasalInjections] }, config, CancellationToken.None);

            result.Success.Should().BeTrue();
            return result.DosesUnreadable;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ssv2_WhenPublishDoesNotLand_KeepsTheCursorAndRefetchesTheSameRecords(bool publishThrows)
    {
        var cursorStore = new InMemoryConnectorStateStore();
        var handler = new RoutingHandler(path =>
            path.Contains("/api/v2/cgm/egvs")
                ? EgvPage(["e1", "e2"], "2026-06-03T00:00:00.000Z", "g1", lastPage: true)
                : Json("{\"lastPage\":true}"));

        var failing = new Mock<IConnectorPublisher>();
        failing.Setup(p => p.IsAvailable).Returns(true);
        var glucosePublish = failing.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
            It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()));
        if (publishThrows)
            glucosePublish.ThrowsAsync(new InvalidOperationException("publish failed"));
        else
            glucosePublish.ReturnsAsync(false);

        var firstRun = await BuildService(handler, cursorStore, failing)
            .SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None);

        firstRun.Success.Should().BeFalse();
        cursorStore.Vendor.Should().NotContainKey("/api/v2/cgm/egvs",
            "records that were fetched but never published must not be skipped by the next sync");

        var publishedGlucose = new List<SensorGlucose>();
        var secondRun = await BuildService(handler, cursorStore, CapturePublisher(publishedGlucose))
            .SyncDataAsync(GlucoseRequest(), Config(), CancellationToken.None);

        secondRun.Success.Should().BeTrue();
        handler.EgvsCursors.Should().Equal(Epoch, Epoch);
        publishedGlucose.Should().HaveCount(2);
        cursorStore.Vendor.Should().ContainKey("/api/v2/cgm/egvs")
            .WhoseValue.Deserialize<GlookoSsv2Cursor>().Should().Be(new GlookoSsv2Cursor("2026-06-03T00:00:00.000Z", "g1"));
    }

    [Fact]
    public async Task Ssv2_OneResourcePublishFailing_DoesNotHoldBackAnotherResourcesCursor()
    {
        var cursorStore = new InMemoryConnectorStateStore();
        var handler = new RoutingHandler(path =>
        {
            if (path.Contains("/api/v2/cgm/egvs"))
                return EgvPage(["e1"], "2026-06-03T00:00:00.000Z", "g1", lastPage: true);
            if (path.Contains("/api/v2/notes"))
                return Json("{\"notes\":[{\"timestamp\":\"2026-06-01T08:00:00.000Z\",\"value\":\"n\",\"guid\":\"n1\"}],"
                            + "\"lastPage\":true,\"lastUpdatedAt\":\"2026-06-04T00:00:00.000Z\",\"lastGuid\":\"n1\"}");
            return Json("{\"lastPage\":true}");
        });

        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        publisher.Setup(p => p.Metadata.PublishNotesAsync(
                It.IsAny<IEnumerable<Note>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await BuildService(handler, cursorStore, publisher).SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.Notes] },
            Config(), CancellationToken.None);

        cursorStore.Vendor.Should().NotContainKey("/api/v2/cgm/egvs");
        cursorStore.Vendor.Should().ContainKey("/api/v2/notes")
            .WhoseValue.Deserialize<GlookoSsv2Cursor>().Should().Be(new GlookoSsv2Cursor("2026-06-04T00:00:00.000Z", "n1"));
    }

    [Fact]
    public async Task Ssv2_CursorPendingFromARejectedPass_IsNotCommittedByTheForbiddenRetry()
    {
        var cursorStore = new InMemoryConnectorStateStore();
        var egvsRequests = 0;
        var bolusRequests = 0;
        var handler = new RoutingHandler(path =>
        {
            if (path.Contains("/api/v2/cgm/egvs"))
                return ++egvsRequests == 1
                    ? EgvPage(["e1"], "2026-06-03T00:00:00.000Z", "g1", lastPage: true)
                    : new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (path.Contains("/api/v2/pumps/normal_boluses") && ++bolusRequests == 1)
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            return Json("{\"lastPage\":true}");
        });

        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        await BuildService(handler, cursorStore, publisher)
            .SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses] }, Config(), CancellationToken.None);

        egvsRequests.Should().BeGreaterThan(1, "the forbidden response must have forced a second pass");
        cursorStore.Vendor.Should().NotContainKey("/api/v2/cgm/egvs",
            "a cursor whose records the first pass failed to publish must not be committed by the retry");
    }

    [Fact]
    public async Task Ssv2_BatchFeeds_StoreTheirCursorsOnlyWhenEveryBatchPublishLands()
    {
        var cursorStore = new InMemoryConnectorStateStore();
        var handler = new RoutingHandler(path =>
        {
            if (path.Contains("/api/v2/pumps/normal_boluses"))
                return Json("{\"normalBoluses\":[{\"pumpTimestamp\":\"2026-06-01T08:00:00.000Z\",\"timestamp\":\"2026-06-01T08:00:00.000Z\","
                            + "\"insulinDelivered\":2.0,\"deliveredUnits\":2.0,\"programmedUnits\":2.0,\"carbsInput\":0}],"
                            + "\"lastPage\":true,\"lastUpdatedAt\":\"2026-06-05T00:00:00.000Z\",\"lastGuid\":\"b1\"}");
            if (path.Contains("/api/v2/readings"))
                return Json("{\"readings\":[{\"timestamp\":\"2026-06-01T09:00:00.000Z\",\"value\":10000,\"guid\":\"r1\"}],"
                            + "\"lastPage\":true,\"lastUpdatedAt\":\"2026-06-06T00:00:00.000Z\",\"lastGuid\":\"r1\"}");
            return Json("{\"lastPage\":true}");
        });
        var request = new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.ManualBG] };

        var rejecting = BatchPublisher(manualBgLands: false);
        await BuildService(handler, cursorStore, rejecting).SyncDataAsync(request, Config(), CancellationToken.None);

        cursorStore.Vendor.Should().NotContainKey(GlookoConstants.Ssv2CursorKey(GlookoConstants.NormalBolusesPath, SyncDataType.Boluses));
        cursorStore.Vendor.Should().NotContainKey(GlookoConstants.Ssv2CursorKey(GlookoConstants.MeterReadingsPath, SyncDataType.ManualBG),
            "one rejected publish in the batch holds back every feed that fed it");

        await BuildService(handler, cursorStore, BatchPublisher(manualBgLands: true))
            .SyncDataAsync(request, Config(), CancellationToken.None);

        cursorStore.Vendor.Should().ContainKey(GlookoConstants.Ssv2CursorKey(GlookoConstants.NormalBolusesPath, SyncDataType.Boluses))
            .WhoseValue.Deserialize<GlookoSsv2Cursor>().Should().Be(new GlookoSsv2Cursor("2026-06-05T00:00:00.000Z", "b1"));
        cursorStore.Vendor.Should().ContainKey(GlookoConstants.Ssv2CursorKey(GlookoConstants.MeterReadingsPath, SyncDataType.ManualBG))
            .WhoseValue.Deserialize<GlookoSsv2Cursor>().Should().Be(new GlookoSsv2Cursor("2026-06-06T00:00:00.000Z", "r1"));
    }

    // Regression guard for the SupportedDataTypes gap: Notes/Activity (and the health feeds gated
    // under Activity) were absent from SupportedDataTypes, so activeTypes could never contain them and
    // the feeds were unreachable dead code. These assert the feeds are actually fetched when requested.

    [Fact]
    public async Task Ssv2_NotesRequest_FetchesNotesFeed()
    {
        var handler = new RoutingHandler(_ => Json("{\"lastPage\":true}"));
        var service = BuildService(handler, new InMemoryConnectorStateStore(), CapturePublisher(new List<SensorGlucose>()));

        await service.SyncDataAsync(new SyncRequest { DataTypes = [SyncDataType.Notes] }, Config(), CancellationToken.None);

        handler.RequestedPaths.Should().Contain(p => p.Contains("/api/v2/notes"),
            "Notes must be reachable (it must be in SupportedDataTypes)");
    }

    [Fact]
    public async Task Ssv2_ActivityRequest_FetchesExerciseAndStepFeeds()
    {
        var handler = new RoutingHandler(_ => Json("{\"lastPage\":true}"));
        var service = BuildService(handler, new InMemoryConnectorStateStore(), CapturePublisher(new List<SensorGlucose>()));

        await service.SyncDataAsync(new SyncRequest { DataTypes = [SyncDataType.Activity] }, Config(), CancellationToken.None);

        handler.RequestedPaths.Should().Contain(p => p.Contains("/api/v2/exercises"));
        handler.RequestedPaths.Should().Contain(p => p.Contains("/api/v2/validic/routines"));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task Ssv2_PatientDeviceCursors_AreCommittedOnlyWhenThePublishLands(
        bool publishLands, bool publisherAvailable, bool cursorsCommitted)
    {
        var cursorStore = new InMemoryConnectorStateStore();
        var published = new List<PatientDevice>();
        var publisher = DevicePublisher(publishLands, publisherAvailable, published);

        await BuildService(DeviceHandler(softDeleted: false), cursorStore, publisher)
            .SyncDataAsync(DeviceEventsRequest(), Config(), CancellationToken.None);

        published.Should().HaveCount(publisherAvailable ? 2 : 0, "one pump and one CGM device");
        foreach (var feed in new[] { "/api/v2/pumps", "/api/v2/cgm_devices" })
        {
            if (cursorsCommitted)
                cursorStore.Vendor.Should().ContainKey(feed);
            else
                cursorStore.Vendor.Should().NotContainKey(feed);
        }
    }

    [Fact]
    public async Task Ssv2_WhenThereAreNoPatientDevices_NothingIsPublishedAndTheFeedCursorsAreStillCommitted()
    {
        var cursorStore = new InMemoryConnectorStateStore();
        var published = new List<PatientDevice>();
        var publisher = DevicePublisher(publishLands: false, available: true, published);

        await BuildService(DeviceHandler(softDeleted: true), cursorStore, publisher)
            .SyncDataAsync(DeviceEventsRequest(), Config(), CancellationToken.None);

        published.Should().BeEmpty();
        publisher.Verify(p => p.Device.PublishPatientDevicesAsync(
            It.IsAny<IEnumerable<PatientDevice>>(), It.IsAny<string>(),
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
        cursorStore.Vendor.Should().ContainKey("/api/v2/pumps");
        cursorStore.Vendor.Should().ContainKey("/api/v2/cgm_devices");
    }

    /// <summary>
    /// A pump event is counted only when its save succeeded, and a save that failed fails the run. The
    /// type keeps a count of 0, which says that it was checked.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Ssv2_PumpEvents_AreCountedOnlyWhenTheirSaveSucceeded(bool lands, int counted)
    {
        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Device.PublishDeviceEventsAsync(
                It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lands);
        var handler = new RoutingHandler(path => path.Contains(GlookoConstants.Ssv2PumpEventsPath)
            ? Json("{\"events\":[{\"guid\":\"pe1\",\"type\":\"reservoir_change\",\"pumpTimestamp\":\"2026-06-01T08:00:00.000Z\"}],\"lastPage\":true}")
            : Json("{\"lastPage\":true}"));

        var result = await BuildService(handler, new InMemoryConnectorStateStore(), publisher)
            .SyncDataAsync(DeviceEventsRequest(), Config(), CancellationToken.None);

        result.Success.Should().Be(lands, string.Join("; ", result.Errors));
        result.ItemsSynced[SyncDataType.DeviceEvents].Should().Be(counted);
    }

    private static SyncRequest DeviceEventsRequest() => new() { DataTypes = [SyncDataType.DeviceEvents] };

    private static RoutingHandler DeviceHandler(bool softDeleted)
    {
        var deleted = softDeleted ? "true" : "false";
        string Page(string array, string guid) =>
            $"{{\"{array}\":[{{\"guid\":\"{guid}\",\"serialNumber\":\"sn-{guid}\",\"brand\":\"Brand\","
            + $"\"model\":\"Model\",\"softDeleted\":{deleted}}}],\"lastPage\":true,"
            + $"\"lastUpdatedAt\":\"2026-06-04T00:00:00.000Z\",\"lastGuid\":\"{guid}\"}}";
        return new RoutingHandler(path =>
            path.Contains("/api/v2/cgm_devices") ? Json(Page("cgmDevices", "c1"))
            : path.Contains("/api/v2/pumps?") || path.EndsWith("/api/v2/pumps") ? Json(Page("pumps", "p1"))
            : Json("{\"lastPage\":true}"));
    }

    private static Mock<IConnectorPublisher> DevicePublisher(
        bool publishLands, bool available, List<PatientDevice> sink)
    {
        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.Setup(p => p.IsAvailable).Returns(available);
        publisher.Setup(p => p.Device.PublishPatientDevicesAsync(
                It.IsAny<IEnumerable<PatientDevice>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<PatientDevice>, string, WriteOrigin, CancellationToken>(
                (d, _, _, _) => sink.AddRange(d))
            .ReturnsAsync(publishLands);
        return publisher;
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static SyncRequest GlucoseRequest() => new() { DataTypes = [SyncDataType.Glucose] };
    private static SyncRequest AllTypesRequest() => new()
    {
        DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.CarbIntake],
    };

    /// <summary>
    /// SSV2 resumes every resource from its own cursor, so the scheduled run is not put on the
    /// windowed path's walk schedule: no walk stamp is recorded afterwards.
    /// </summary>
    [Fact]
    public async Task Ssv2_ScheduledRun_IsNotPutOnTheFullWalkSchedule()
    {
        var store = new InMemoryConnectorStateStore();
        var handler = new RoutingHandler(path =>
            path.Contains("/api/v2/cgm/egvs") ? EgvPage(["g1"], "2026-06-02T00:00:00Z", "g1", lastPage: true)
            : Json("{\"lastPage\":true}"));
        var service = BuildService(handler, store, CapturePublisher([]));

        await service.SyncDataAsync(Config(), CancellationToken.None);

        store.Resume.Keys.Should().NotContain(GlookoConstants.FullWalkStamp);
        store.Resume.Keys.Should().NotContain(GlookoConstants.FullWalkAttemptStamp);
    }

    /// <summary>
    /// SSV2's cursors start at the account's first record, so a range with no start date reads every
    /// feed from there, sending no start date. The pump-mode graph needs one and reads the
    /// registration's reach.
    /// </summary>
    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task Ssv2_AWindowWithNoLowerBound_ReadsEveryFeedFromTheFirstRecord(string shape)
    {
        var now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var handler = new RoutingHandler(path => path.Contains("/api/v2/cgm/egvs")
            ? EgvPage(["e1"], "2026-02-01T00:00:00.000Z", "g1", lastPage: true)
            : Json("{\"lastPage\":true}"));
        var service = BuildService(
            handler, new InMemoryConnectorStateStore(), CapturePublisher([]), clock: new FakeTimeProvider(now));

        var result = await service.SyncDataAsync(
            NoLowerBound.Request(shape, now.UtcDateTime, [SyncDataType.Glucose, SyncDataType.StateSpans]),
            Config(), CancellationToken.None);

        result.Success.Should().BeTrue();
        handler.EgvsCursors.Should().Equal(Epoch);
        handler.RequestedPaths.Where(p => p.StartsWith("/api/v2/", StringComparison.Ordinal))
            .Should().NotBeEmpty()
            .And.OnlyContain(p => QueryValue(p, "startDate") == string.Empty);
        var sixMonthsBack = now.UtcDateTime.AddMonths(-6).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        handler.RequestedPaths.Where(p => p.StartsWith(GlookoConstants.V3GraphDataPath, StringComparison.Ordinal))
            .Select(p => QueryValue(p, "startDate")).Min().Should().Be(sixMonthsBack);
    }

    private static GlookoConnectorConfiguration Config() => new()
    {
        ConnectSource = ConnectSource.Glooko,
        Email = "user@example.com",
        Password = "secret",
        Server = GlookoConstants.RegionEU,
        UseSsv2Sync = true,
        SyncGlucose = true,
        SyncBoluses = true,
        SyncCarbIntake = true,
    };

    private static GlookoConnectorService BuildService(
        RoutingHandler handler, IConnectorStateStore state, Mock<IConnectorPublisher> publisher,
        ILogger<GlookoConnectorService>? logger = null, TimeProvider? clock = null)
    {
        publisher.SetupGet(p => p.State).Returns(state);
        return BuildService(handler, publisher.Object, logger, clock);
    }

    private static GlookoConnectorService BuildService(
        RoutingHandler handler, IConnectorPublisher publisher, ILogger<GlookoConnectorService>? logger = null,
        TimeProvider? clock = null) =>
        new(
            new HttpClient(handler),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            logger ?? NullLogger<GlookoConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new FixedGlookoTokenProvider(),
            clock ?? TimeProvider.System,
            publisher,
            mealMatchLinker: null,
            timezoneTimelineService: null,
            endpointPause: TimeSpan.Zero);

    private static Mock<IConnectorPublisher> CapturePublisher(List<SensorGlucose> sink)
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (g, _, _, _) => sink.AddRange(g))
            .ReturnsAsync(true);
        return publisher;
    }

    private static Mock<IConnectorPublisher> BatchPublisher(bool manualBgLands)
    {
        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Treatments.PublishBolusesAsync(
                It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        publisher.Setup(p => p.Treatments.PublishBGChecksAsync(
                It.IsAny<IEnumerable<BGCheck>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(manualBgLands);
        return publisher;
    }

    private static HttpResponseMessage EgvPage(string[] guids, string nextCursor, string nextGuid, bool lastPage)
    {
        var egvs = string.Join(",", guids.Select((g, i) =>
            $"{{\"displayTime\":\"2026-06-0{i + 1}T08:00:00.000Z\",\"glucoseValue\":10000,\"guid\":\"{g}\",\"calculated\":false,\"softDeleted\":false}}"));
        var lp = lastPage ? "true" : "false";
        return Json($"{{\"egvs\":[{egvs}],\"lastPage\":{lp},\"lastUpdatedAt\":\"{nextCursor}\",\"lastGuid\":\"{nextGuid}\"}}");
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static string QueryValue(string pathAndQuery, string key)
    {
        var marker = key + "=";
        var start = pathAndQuery.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return string.Empty;
        start += marker.Length;
        var end = pathAndQuery.IndexOf('&', start);
        return end < 0 ? pathAndQuery[start..] : pathAndQuery[start..end];
    }

    private sealed class RoutingHandler(Func<string, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<string> RequestedPaths { get; } = [];
        public List<string> EgvsCursors { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.PathAndQuery ?? string.Empty;
            RequestedPaths.Add(path);
            if (path.Contains("/api/v2/cgm/egvs"))
                EgvsCursors.Add(QueryValue(path, "lastUpdatedAt"));
            return Task.FromResult(route(path));
        }
    }

    private sealed class FixedGlookoTokenProvider : GlookoAuthTokenProvider
    {
        public FixedGlookoTokenProvider()
            : base(new HttpClient(), new ConnectorTokenCache(TimeProvider.System),
                   new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
                   ResolvedTenant.Accessor(), NullLogger<GlookoAuthTokenProvider>.Instance,
                   Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System)
        { }

        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            GlookoConnectorConfiguration config, CancellationToken cancellationToken)
        {
            var userData = JsonSerializer.Serialize(
                new GlookoUserData { User = new GlookoUserLogin { GlookoCode = "eu-test-code" } });
            return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
                ("_logbook-web_session=sess", DateTime.UtcNow.AddHours(1),
                 new Dictionary<string, string> { ["SessionCookie"] = "_logbook-web_session=sess", ["UserData"] = userData }));
        }
    }
}
