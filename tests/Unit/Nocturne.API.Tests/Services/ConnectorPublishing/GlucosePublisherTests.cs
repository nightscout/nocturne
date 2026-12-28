using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Connectors.Core.Models;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Entries;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

[Trait("Category", "Unit")]
public class GlucosePublisherTests
{
    private readonly Mock<IEntryService> _mockEntryService;
    private readonly Mock<ISensorGlucoseRepository> _mockSensorGlucoseRepository;
    private readonly Mock<IMeterGlucoseRepository> _mockMeterGlucoseRepository;
    private readonly Mock<ICalibrationRepository> _mockCalibrationRepository;
    private readonly Mock<IPatientDeviceStamper> _mockPatientDeviceStamper;
    private readonly PublishSkipTally _tally = new();
    private readonly Mock<IRejectedUploadRecorder> _rejected = new();
    private readonly GlucosePublisher _publisher;

    public GlucosePublisherTests()
    {
        _mockEntryService = new Mock<IEntryService>();
        _mockSensorGlucoseRepository = new Mock<ISensorGlucoseRepository>();
        _mockMeterGlucoseRepository = new Mock<IMeterGlucoseRepository>();
        _mockCalibrationRepository = new Mock<ICalibrationRepository>();
        _mockPatientDeviceStamper = new Mock<IPatientDeviceStamper>();

        _publisher = new GlucosePublisher(
            _mockEntryService.Object,
            Mock.Of<IDecomposedEntryKeys>(),
            new WithdrawnReadings(Mock.Of<IDecomposedEntryKeys>(), NullLogger<WithdrawnReadings>.Instance),
            _mockSensorGlucoseRepository.Object,
            _mockMeterGlucoseRepository.Object,
            _mockCalibrationRepository.Object,
            _mockPatientDeviceStamper.Object,
            new AuditContext(),
            _tally,
            new SettableTenantAccessor(), Mock.Of<IDocumentProcessingService>(), TimeProvider.System, _rejected.Object, NullLogger<GlucosePublisher>.Instance
        );
    }

    [Fact]
    public async Task AFutureDatedReading_IsCountedAsRefused_AndItsCauseIsKept()
    {
        List<RefusedUpload> kept = [];
        _rejected.Setup(r => r.RecordAsync(It.IsAny<IReadOnlyList<RefusedUpload>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<RefusedUpload> refused, CancellationToken _) => kept.AddRange(refused));
        _mockSensorGlucoseRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<SensorGlucose>([], 0));
        var now = DateTime.UtcNow;
        SensorGlucose At(DateTime time) => new() { Timestamp = time, Mgdl = 120, Device = "G7", App = "cloud" };

        await _publisher.PublishSensorGlucoseAsync(
            [At(now.AddYears(3)), At(now), At(now.AddYears(4))], "dexcom-connector", WriteOrigin.Live);

        _tally.Refused.Should().Be(2);
        kept.Should().Equal(Enumerable.Repeat(
            new RefusedUpload("entry", FutureDatedReadings.Message, "dexcom-connector", "cloud", "G7"), 2));
        _mockSensorGlucoseRepository.Verify(r => r.BulkCreateAsync(
            It.Is<IEnumerable<SensorGlucose>>(written => written.Single().Timestamp == now),
            WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void AnEntryWithoutAFlagKeepsItsFingerprint()
    {
        var entry = new Entry
        {
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 120,
            Direction = "Flat",
            Device = "dev",
            IsValid = true,
        };

        GlucosePublisher.UpstreamFingerprint(entry).Should().Be(DecomposerBase.Fingerprint(
        [
            entry.Type, entry.Mills, entry.Sgv, entry.Mgdl, entry.Mbg, entry.Direction, entry.Trend,
            entry.TrendRate, entry.Delta, entry.Noise, entry.Filtered, entry.Unfiltered, entry.Rssi,
            entry.Slope, entry.Intercept, entry.Scale, entry.Device, entry.Notes, entry.IsValid,
        ]));
    }

    [Fact]
    public void AFlaggedEntryHashesTheRawQualityAndSensorStatusAfterTheTag()
    {
        var entry = new Entry { Type = "sgv", Mills = 1, Quality = "Invalid", SensorStatus = "G7:Errors/info2" };

        GlucosePublisher.UpstreamFingerprint(entry).Should().Be(DecomposerBase.Fingerprint(
        [
            entry.Type, entry.Mills, entry.Sgv, entry.Mgdl, entry.Mbg, entry.Direction, entry.Trend,
            entry.TrendRate, entry.Delta, entry.Noise, entry.Filtered, entry.Unfiltered, entry.Rssi,
            entry.Slope, entry.Intercept, entry.Scale, entry.Device, entry.Notes, entry.IsValid,
            "quality", "Invalid", "G7:Errors/info2",
        ]));
    }

    [Fact]
    public void TheQualityAndTheSensorStatusAreNotInterchangeableInTheFingerprint()
    {
        var plain = GlucosePublisher.UpstreamFingerprint(new Entry { Type = "sgv", Mills = 1 });
        var quality = GlucosePublisher.UpstreamFingerprint(new Entry { Type = "sgv", Mills = 1, Quality = "Invalid" });
        var status = GlucosePublisher.UpstreamFingerprint(new Entry { Type = "sgv", Mills = 1, SensorStatus = "Invalid" });

        var outside = GlucosePublisher.UpstreamFingerprint(new Entry { Type = "sgv", Mills = 1, OutsideSensorRange = "Above" });
        var below = GlucosePublisher.UpstreamFingerprint(new Entry { Type = "sgv", Mills = 1, OutsideSensorRange = "Below" });
        new[] { plain, quality, status, outside, below }.Distinct().Should().HaveCount(5);
    }

    [Fact]
    public async Task PublishEntriesAsync_DelegatesToEntryService()
    {
        var entries = new List<Entry> { new() { Id = "1" } };
        _mockEntryService
            .Setup(s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. entries]);

        var result = await _publisher.PublishEntriesAsync(entries, "test-source", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockEntryService.Verify(
            s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task PublishEntriesAsync_ForwardsWriteOrigin_SoBackfillsDoNotBroadcastAsLive()
    {
        // Regression: the publisher dropped its origin, so a first-ever full-history import
        // decomposed everything as Live — broadcasting years of entries to connected clients.
        var entries = new List<Entry> { new() { Id = "1" } };
        _mockEntryService
            .Setup(s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. entries]);

        await _publisher.PublishEntriesAsync(entries, "test-source", WriteOrigin.Backfill);

        _mockEntryService.Verify(
            s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishEntriesAsync_ReturnsFalse_OnAStoreFailure(Exception failure)
    {
        _mockEntryService
            .Setup(s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var result = await _publisher.PublishEntriesAsync(
            new List<Entry> { new() { Id = "1", Sgv = 120 } }, "test-source", WriteOrigin.Live);

        result.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task PublishEntriesAsync_Propagates_ADefect(Exception defect)
    {
        _mockEntryService
            .Setup(s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => _publisher.PublishEntriesAsync(
            new List<Entry> { new() { Id = "1", Sgv = 120 } }, "test-source", WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task PublishEntriesAsync_WritesNothing_ForAnEmptyBatch()
    {
        // A connector sync that found nothing new still calls its publishers; the sibling
        // PublishAsync has always skipped that, this path did not.
        var result = await _publisher.PublishEntriesAsync([], "test-source", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockEntryService.Verify(
            s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task PublishSensorGlucoseAsync_WritesThroughRepository_ForPublishedReadings()
    {
        var records = new List<SensorGlucose>
        {
            new() { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-5), DataSource = DataSources.DexcomConnector },
            new() { Mgdl = 130, Timestamp = DateTime.UtcNow, DataSource = DataSources.DexcomConnector },
        };

        // BulkCreateAsync routes through the repository chokepoint, which fires the realtime "entries"
        // broadcast itself — the publisher no longer emits events directly.
        var inserted = new List<SensorGlucose> { records[1] };
        _mockSensorGlucoseRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. inserted]);

        var result = await _publisher.PublishSensorGlucoseAsync(records, DataSources.DexcomConnector, WriteOrigin.Live);

        result.Should().BeTrue();
        _mockSensorGlucoseRepository.Verify(
            r => r.BulkCreateAsync(
                It.Is<IEnumerable<SensorGlucose>>(l => l.Count() == 2),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PublishSensorGlucoseAsync_WritesNoReadingDatedPastTheMargin_AndCountsItRefused()
    {
        var current = new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow, DataSource = DataSources.DexcomConnector };
        var backfilled = new SensorGlucose
        {
            Mgdl = 400,
            Timestamp = new DateTime(2161, 2, 18, 20, 30, 31, DateTimeKind.Utc),
            DataSource = DataSources.DexcomConnector,
        };
        IEnumerable<SensorGlucose>? written = null;
        _mockSensorGlucoseRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, WriteOrigin, CancellationToken>((records, _, _) => written = records.ToList())
            .ReturnsAsync([current]);

        var result = await _publisher.PublishSensorGlucoseAsync([backfilled, current], DataSources.DexcomConnector, WriteOrigin.Live);

        result.Should().BeTrue();
        written.Should().Equal(current);
        _tally.Refused.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishSensorGlucoseAsync_ReturnsFalse_OnAStoreFailure(Exception failure)
    {
        _mockSensorGlucoseRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var result = await _publisher.PublishSensorGlucoseAsync(
            [new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow }], DataSources.DexcomConnector, WriteOrigin.Live);

        result.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task PublishSensorGlucoseAsync_Propagates_ADefect(Exception defect)
    {
        _mockSensorGlucoseRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => _publisher.PublishSensorGlucoseAsync(
            [new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow }], DataSources.DexcomConnector, WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task PublishSensorGlucoseAsync_StampsRecordsAsCgm_BeforeWriting()
    {
        var records = new List<SensorGlucose>
        {
            new() { Mgdl = 120, Timestamp = DateTime.UtcNow, DataSource = DataSources.DexcomConnector },
        };
        _mockSensorGlucoseRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await _publisher.PublishSensorGlucoseAsync(records, DataSources.DexcomConnector, WriteOrigin.Live);

        result.Should().BeTrue();
        _mockPatientDeviceStamper.Verify(
            s => s.StampAsync(
                It.Is<IReadOnlyList<IDeviceAttributed>>(l => l.Count == 1),
                It.Is<IReadOnlyList<DeviceCategory>>(c => c.Single() == DeviceCategory.CGM),
                DataSources.DexcomConnector,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetLatestEntryTimestampAsync_ReturnsSensorTimestamp_WhenPresent()
    {
        var expectedDate = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        _mockSensorGlucoseRepository
            .Setup(r => r.GetLatestTimestampAsync(DataSources.NightscoutConnector, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedDate);

        var result = await _publisher.GetLatestEntryTimestampAsync(DataSources.NightscoutConnector, DateTime.MaxValue);

        result.Should().Be(expectedDate);
    }

    [Fact]
    public async Task GetLatestEntryTimestampAsync_FallsBackToMeterTimestamp_ForManualBgOnlySource()
    {
        var meterDate = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        _mockSensorGlucoseRepository
            .Setup(r => r.GetLatestTimestampAsync(DataSources.NightscoutConnector, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);
        _mockMeterGlucoseRepository
            .Setup(r => r.GetLatestTimestampAsync(DataSources.NightscoutConnector, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(meterDate);

        var result = await _publisher.GetLatestEntryTimestampAsync(DataSources.NightscoutConnector, DateTime.MaxValue);

        result.Should().Be(meterDate);
    }

    [Fact]
    public async Task GetLatestEntryTimestampAsync_ReturnsLatestOfSensorAndMeter()
    {
        var sensorDate = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var meterDate = new DateTime(2026, 1, 20, 8, 0, 0, DateTimeKind.Utc);
        _mockSensorGlucoseRepository
            .Setup(r => r.GetLatestTimestampAsync(DataSources.NightscoutConnector, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sensorDate);
        _mockMeterGlucoseRepository
            .Setup(r => r.GetLatestTimestampAsync(DataSources.NightscoutConnector, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(meterDate);

        var result = await _publisher.GetLatestEntryTimestampAsync(DataSources.NightscoutConnector, DateTime.MaxValue);

        result.Should().Be(meterDate);
    }

    [Fact]
    public async Task GetLatestEntryTimestampAsync_ReturnsNull_WhenSourceHasNoData_EvenIfAnotherSourceIsLive()
    {
        // Regression: a tenant migrating from Nightscout while their uploader (e.g. Trio)
        // already pushes glucose directly. The connector has never written a row, so its
        // watermark must be null — a cross-source fallback here made the first sync look
        // incremental and permanently skipped the full-history backfill.
        _mockSensorGlucoseRepository
            .Setup(r => r.GetLatestTimestampAsync(DataSources.NightscoutConnector, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);
        _mockMeterGlucoseRepository
            .Setup(r => r.GetLatestTimestampAsync(DataSources.NightscoutConnector, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);
        _mockEntryService
            .Setup(s => s.GetCurrentEntryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Entry { Date = DateTime.UtcNow });

        var result = await _publisher.GetLatestEntryTimestampAsync(DataSources.NightscoutConnector, DateTime.MaxValue);

        result.Should().BeNull();
        _mockEntryService.Verify(
            s => s.GetCurrentEntryAsync(It.IsAny<CancellationToken>()),
            Times.Never,
            "the watermark must never consult cross-source data");
    }
}
