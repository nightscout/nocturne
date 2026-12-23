using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Verifies that each data type resolves its own catch-up cursor on open-ended (background)
/// syncs, rather than reusing the glucose-derived <see cref="SyncRequest.From"/>. Regression
/// guard for the bug where treatments (boluses/carbs) were permanently stranded behind the
/// glucose cursor: once glucose was current, treatments only ever fetched the last few minutes
/// and historical treatments never backfilled.
/// </summary>
public class NightscoutPerTypeCursorTests
{
    private const int MaxCount = 100;

    private static NightscoutConnectorService CreateService(
        HttpMessageHandler handler,
        NightscoutConnectorConfiguration config,
        DateTime? latestEntry = null,
        DateTime? latestTreatment = null,
        DateTime? latestDeviceStatus = null,
        DateTime? latestActivity = null,
        bool entriesAdvanceTheWatermark = false,
        DateTime? lastEntriesFullReconcile = null)
    {
        var storedEntry = latestEntry;
        var glucose = new Mock<IGlucosePublisher>();
        glucose.Setup(p => p.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => storedEntry);
        glucose.Setup(p => p.PublishEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Entry>, string, WriteOrigin, CancellationToken>((entries, _, _, _) =>
            {
                if (entriesAdvanceTheWatermark)
                    storedEntry = DateTimeOffset.FromUnixTimeMilliseconds(entries.Max(e => e.Mills)).UtcDateTime;
            })
            .ReturnsAsync(true);

        var treatments = new Mock<ITreatmentPublisher>();
        treatments.Setup(p => p.GetOpenSpanTreatmentsAsync(
                It.IsAny<string>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        treatments.Setup(p => p.GetClosedSpanTreatmentsAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        treatments.Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(latestTreatment);
        treatments.Setup(p => p.PublishTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var device = new Mock<IDevicePublisher>();
        device.Setup(p => p.GetLatestDeviceStatusTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(latestDeviceStatus);
        device.Setup(p => p.PublishDeviceStatusAsync(It.IsAny<IEnumerable<DeviceStatus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var metadata = new Mock<IMetadataPublisher>();
        metadata.Setup(p => p.GetLatestActivityTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(latestActivity);

        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(glucose.Object);
        publisher.Setup(p => p.Treatments).Returns(treatments.Object);
        publisher.Setup(p => p.Device).Returns(device.Object);
        publisher.Setup(p => p.Metadata).Returns(metadata.Object);
        var state = new InMemoryConnectorStateStore();
        if (lastEntriesFullReconcile is { } last)
            state.Resume["EntriesFullReconcile"] = last;
        publisher.Setup(p => p.State).Returns(state);

        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(config.Url) };

        return new NightscoutConnectorService(
            httpClient,
            new ConnectorServerResolver<NightscoutConnectorConfiguration>(null, null, null),
            Mock.Of<ILogger<NightscoutConnectorService>>(),
            Mock.Of<IRetryDelayStrategy>(),
            new ConnectorRegistration<NightscoutConnectorConfiguration>(config, "Nightscout"),
            new NightscoutLookups(),
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            publisher.Object);
    }

    private static NightscoutConnectorConfiguration Config() => new()
    {
        Url = "https://nightscout.example.com",
        ApiSecret = "test-secret",
        MaxCount = MaxCount,
    };

    /// <summary>
    /// Recovers the cursor a request's <c>find[created_at][$gte]</c> bound was derived from. The
    /// wire bound is widened by the max-UTC-offset envelope so offset-formatted created_at values
    /// still fall inside it; these tests are about which cursor each data type picks, not the
    /// envelope.
    /// </summary>
    private static DateTime ExtractCursor(string url)
    {
        var decoded = Uri.UnescapeDataString(url);
        var match = Regex.Match(decoded, @"\$gte\]=([^&]+)");
        match.Success.Should().BeTrue($"request URL should carry a created_at lower bound: {decoded}");
        return DateTime.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            .ToUniversalTime()
            .Add(TimeSpan.FromHours(14));
    }

    /// <summary>The catch-up crawl, which a re-read of the recent window follows.</summary>
    private static string TreatmentsUrl(SequentialMockHandler handler) =>
        handler.RequestUrls.First(u => u.Contains("treatments.json"));

    private static string DeviceStatusUrl(SequentialMockHandler handler) =>
        handler.RequestUrls.First(u => u.Contains("devicestatus.json"));

    [Fact]
    public async Task Treatments_OpenEndedSync_NoPriorTreatments_ImportsFullHistory_NotGlucoseCursor()
    {
        // Glucose is fully caught up (latest entry ~now), but no treatments exist yet. With no
        // prior treatments the initial backfill must import the source's full history (no lower
        // bound) and must NOT inherit the recent glucose cursor.
        var now = DateTime.UtcNow;
        var handler = new SequentialMockHandler();
        handler.Enqueue(JsonResponse(Array.Empty<Entry>()));      // auth check
        handler.Enqueue(JsonResponse(Array.Empty<Treatment>()));  // treatments page (empty)

        var config = Config();
        var service = CreateService(handler, config, latestEntry: now, latestTreatment: null);

        // Open-ended background sync: From is the glucose-derived cursor (~now), To is null.
        var request = new SyncRequest
        {
            From = now.AddMinutes(-5),
            To = null,
            DataTypes = [SyncDataType.Boluses],
        };

        var result = await service.SyncDataAsync(request, config, CancellationToken.None);

        result.Success.Should().BeTrue();
        Uri.UnescapeDataString(TreatmentsUrl(handler)).Should().NotContain("$gte",
            "with no treatments yet, the initial backfill imports the full history (no lower bound), " +
            "not the recent glucose cursor");
    }

    [Fact]
    public async Task Glucose_InitialSync_NoPriorData_ImportsFullHistory_NoLowerBound()
    {
        // No glucose entries exist yet → the initial background sync imports the source's full
        // history (no lower bound), not a capped window.
        var handler = new SequentialMockHandler();

        var config = Config();
        var service = CreateService(handler, config, latestEntry: null);

        // Background entry point (no explicit since): the framework derives From/To.
        var result = await service.SyncDataAsync(config, CancellationToken.None);

        result.Success.Should().BeTrue();
        var entriesPage = handler.RequestUrls.Single(u =>
            u.Contains("entries.json") && u.Contains($"count={MaxCount}"));
        Uri.UnescapeDataString(entriesPage).Should().NotContain("$gte",
            "with no prior glucose data the initial sync imports the full history (no lower bound)");
    }

    [Fact]
    public async Task Treatments_OpenEndedSync_WithExistingTreatments_CatchUpFromOwnLatest()
    {
        var now = DateTime.UtcNow;
        var treatmentLatest = now.AddDays(-2);
        var handler = new SequentialMockHandler();
        handler.Enqueue(JsonResponse(Array.Empty<Entry>()));
        handler.Enqueue(JsonResponse(Array.Empty<Treatment>()));

        var config = Config();
        var service = CreateService(handler, config, latestEntry: now, latestTreatment: treatmentLatest);

        var request = new SyncRequest { From = now.AddMinutes(-5), To = null, DataTypes = [SyncDataType.Boluses] };

        await service.SyncDataAsync(request, config, CancellationToken.None);

        var cursor = ExtractCursor(TreatmentsUrl(handler));
        // Catch-up resumes from the latest treatment minus a small overlap, independent of glucose.
        cursor.Should().BeCloseTo(treatmentLatest.AddMinutes(-5), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Treatments_ExplicitRange_HonoursRequestFrom()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var handler = new SequentialMockHandler();
        handler.Enqueue(JsonResponse(Array.Empty<Entry>()));
        handler.Enqueue(JsonResponse(Array.Empty<Treatment>()));

        var config = Config();
        var service = CreateService(handler, config, latestTreatment: null);

        // Explicit range (To set) — e.g. a manual re-import — must be honoured verbatim.
        var request = new SyncRequest
        {
            From = from,
            To = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            DataTypes = [SyncDataType.Boluses],
        };

        await service.SyncDataAsync(request, config, CancellationToken.None);

        var cursor = ExtractCursor(TreatmentsUrl(handler));
        cursor.Should().BeCloseTo(from, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DeviceStatus_OpenEndedSync_NoWatermark_ImportsFullHistoryThenResumesFromWhereItReached()
    {
        // No device status stored → the whole history, spread across runs by the low-water mark.
        // Falling back to request.From would leave everything older than it out of reach for good.
        // A status with no APS, pump or uploader fields leaves no stored watermark, so the next run
        // resumes from the newest status the crawl published rather than crawling it all again.
        var from = DateTime.UtcNow.AddHours(-1);
        var newest = DateTime.UtcNow.AddHours(-2);
        var handler = new SequentialMockHandler();
        handler.Enqueue(JsonResponse(Array.Empty<Entry>()));
        handler.Enqueue(JsonResponse(new[] { new DeviceStatus { Id = "xdrip", CreatedAt = newest.ToString("O") } }));

        var config = Config();
        var service = CreateService(handler, config, latestDeviceStatus: null);

        var request = new SyncRequest { From = from, To = null, DataTypes = [SyncDataType.DeviceStatus] };

        await service.SyncDataAsync(request, config, CancellationToken.None);
        Uri.UnescapeDataString(DeviceStatusUrl(handler)).Should().NotContain("$gte");

        handler.RequestUrls.Clear();
        await service.SyncDataAsync(request, config, CancellationToken.None);
        ExtractCursor(handler.RequestUrls.First(u => u.Contains("devicestatus.json")))
            .Should().BeCloseTo(newest.AddMinutes(-5), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ScheduledSyncTwice_SecondRunAsksForGlucoseOnlyFromTheFirstRunsNewestEntry()
    {
        var newest = DateTime.UtcNow.AddHours(-1);
        var handler = new SequentialMockHandler();
        handler.Enqueue(JsonResponse(Array.Empty<Entry>()));
        handler.Enqueue(JsonResponse(new[] { new Entry { Mills = newest.ToMills(), Sgv = 120, Type = "sgv" } }));

        var config = Config();
        var service = CreateService(
            handler, config, entriesAdvanceTheWatermark: true, lastEntriesFullReconcile: DateTime.UtcNow);

        (await service.SyncDataAsync(config, CancellationToken.None)).Success.Should().BeTrue();
        handler.RequestUrls.First(u => u.Contains("entries.json") && u.Contains($"count={MaxCount}"))
            .Should().NotContain("$gte", "nothing was stored, so the first run reads the whole history");

        handler.RequestUrls.Clear();
        (await service.SyncDataAsync(config, CancellationToken.None)).Success.Should().BeTrue();
        var scheduled = handler.RequestUrls.First(u => u.Contains("entries.json") && u.Contains($"count={MaxCount}"));

        // The wire bound reaches below the resume point by the recent re-read window, so the
        // second run is compared with a catch-up a caller started from the resume point itself.
        // The full reconcile recorded at the start keeps both to that window.
        handler.RequestUrls.Clear();
        await service.SyncDataAsync(
            new SyncRequest { From = newest.AddMinutes(-5), DataTypes = [SyncDataType.Glucose] }, config, CancellationToken.None);
        var fromResumePoint = handler.RequestUrls.First(u => u.Contains("entries.json") && u.Contains($"count={MaxCount}"));

        Uri.UnescapeDataString(scheduled).Should().Contain("$gte").And.Be(Uri.UnescapeDataString(fromResumePoint));
    }

    private static HttpResponseMessage JsonResponse<T>(T data) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(data), System.Text.Encoding.UTF8, "application/json"),
        };

    private sealed class SequentialMockHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();
        public List<string> RequestUrls { get; } = [];

        public void Enqueue(HttpResponseMessage response) => _responses.Enqueue(response);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUrls.Add(request.RequestUri?.PathAndQuery ?? "");
            return Task.FromResult(_responses.Count == 0
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json"),
                }
                : _responses.Dequeue());
        }
    }
}
