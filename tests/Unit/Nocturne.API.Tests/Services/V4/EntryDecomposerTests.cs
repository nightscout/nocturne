using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Core.Contracts.V4;
using Nocturne.API.Services.Entries;
using Nocturne.API.Tests.TestDoubles;

namespace Nocturne.API.Tests.Services.V4;

public class EntryDecomposerTests : IDisposable
{
    private readonly NocturneDbContext _context;
    private readonly EntryDecomposer _decomposer;

    public EntryDecomposerTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var mockDedup = new Mock<IDuplicateLinker>();
        var ctxFactory = new TestNocturneDbContextFactory(_context);
        var sgRepo = new SensorGlucoseRepository(ctxFactory, mockDedup.Object, new AuditContext(), NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);
        var mgRepo = new MeterGlucoseRepository(ctxFactory, new AuditContext(), NullLogger<MeterGlucoseRepository>.Instance);
        var calRepo = new CalibrationRepository(ctxFactory, new AuditContext(), NullLogger<CalibrationRepository>.Instance);

        var mockConfigProvider = new Mock<IGlucoseProcessingConfigProvider>();
        mockConfigProvider.Setup(x => x.GetSourceDefaultsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<GlucoseProcessingSourceDefault>());
        mockConfigProvider.Setup(x => x.GetPreferredProcessingAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((GlucoseProcessing?)null);
        var glucoseResolver = new GlucoseProcessingResolver(mockConfigProvider.Object);

        _decomposer = EntryDecomposerDoubles.Build(
            sensorGlucose: sgRepo, meterGlucose: mgRepo, calibration: calRepo, glucoseResolver: glucoseResolver);
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task DeleteStoredAsync_ARecordThatIsNotAnEntry_Throws()
    {
        var act = () => _decomposer.DeleteStoredAsync(new Note { Id = Guid.CreateVersion7() }, WriteOrigin.Live);

        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("stored");
    }

    #region SGV Decomposition

    [Fact]
    public async Task DecomposeAsync_ReDecomposedSgvEntry_KeepsTheStoredPatientDeviceAttribution()
    {
        var entry = new Entry { Id = "sgv-attribution", Type = "sgv", Mills = 1700000000000, Sgv = 120.0, DataSource = "dexcom-connector" };
        await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);
        var patientDeviceId = Guid.CreateVersion7();
        var stored = _context.SensorGlucose.Single(e => e.LegacyId == "sgv-attribution");
        stored.PatientDeviceId = patientDeviceId;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        // The stamper resolves nothing on the second pass; the rebuilt model must not wipe the stored link.
        await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-attribution").PatientDeviceId.Should().Be(patientDeviceId);
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntry_CreatesSensorGlucoseWithCorrectFields()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "abc123",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 120.0,
            Mgdl = 120.0,
            Mmol = 6.7,
            Direction = "Flat",
            Trend = 4,
            TrendRate = 0.5,
            Noise = 1,
            Device = "dexcom-g6",
            App = "xDrip",
            DataSource = "dexcom-connector",
            UtcOffset = -300
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CorrelationId.Should().NotBeNull();
        result.CreatedRecords.Should().HaveCount(1);
        result.UpdatedRecords.Should().BeEmpty();

        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.LegacyId.Should().Be("abc123");
        sg.Mills.Should().Be(1700000000000);
        sg.Mgdl.Should().Be(120.0);
        sg.Mmol.Should().BeApproximately(120.0 / 18.0182, 0.01);
        sg.Direction.Should().Be(GlucoseDirection.Flat);
        sg.Trend.Should().Be(GlucoseTrend.Flat);
        sg.TrendRate.Should().Be(0.5);
        sg.Noise.Should().Be(1);
        sg.Device.Should().Be("dexcom-g6");
        sg.App.Should().Be("xDrip");
        sg.DataSource.Should().Be("dexcom-connector");
        sg.UtcOffset.Should().Be(-300);
        sg.CorrelationId.Should().Be(result.CorrelationId);
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntryWithRawFields_ReadsBackAsTheLegacyEntryWithThem()
    {
        var entry = new Entry
        {
            Id = "sgv-raw-fields",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 120.0,
            Delta = 0,
            Rssi = 100,
            Filtered = 125_000,
            Unfiltered = 131_500.5,
        };

        await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        var stored = SensorGlucoseMapper.ToDomainModel(_context.SensorGlucose.Single(e => e.LegacyId == "sgv-raw-fields"));
        var projected = EntryProjection.FromSensorGlucose(stored);
        projected.Delta.Should().Be(0);
        projected.Rssi.Should().Be(100);
        projected.Filtered.Should().Be(125_000);
        projected.Unfiltered.Should().Be(131_500.5);
    }

    [Fact]
    public async Task DecomposeAsync_ReSentSgvEntry_ReplacesTheRawFields()
    {
        var entry = new Entry
        {
            Id = "sgv-raw-update", Type = "sgv", Mills = 1700000000000, Sgv = 120.0,
            Delta = 2, Rssi = 90, Filtered = 1, Unfiltered = 2,
        };
        await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        entry.Delta = -3.5;
        entry.Rssi = null;
        entry.Filtered = 3;
        entry.Unfiltered = null;
        await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        var stored = _context.SensorGlucose.Single(e => e.LegacyId == "sgv-raw-update");
        stored.Delta.Should().Be(-3.5);
        stored.Rssi.Should().BeNull();
        stored.Filtered.Should().Be(3);
        stored.Unfiltered.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntryWithoutRawFields_ReadsBackWithoutThem()
    {
        await _decomposer.DecomposeAsync(
            new Entry { Id = "sgv-no-raw", Type = "sgv", Mills = 1700000000000, Sgv = 120.0 }, WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        var projected = EntryProjection.FromSensorGlucose(
            SensorGlucoseMapper.ToDomainModel(_context.SensorGlucose.Single(e => e.LegacyId == "sgv-no-raw")));
        projected.Delta.Should().BeNull();
        projected.Rssi.Should().BeNull();
        projected.Filtered.Should().BeNull();
        projected.Unfiltered.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntry_StoresSgvNotAStaleMgdl()
    {
        var entry = new Entry { Id = "sgv-priority", Type = "sgv", Mills = 1700000000000, Sgv = 130.0, Mgdl = 125.0 };

        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.Mgdl.Should().Be(130.0);
    }

    [Theory]
    [InlineData("{\"sgv\":150}")]
    [InlineData("{\"sgv\":\"150\"}")]
    [InlineData("{\"mgdl\":150}")]
    public async Task PatchEntryAsync_ChangingOneGlucoseField_StoresAndServesTheNewValue(string patch)
    {
        await _decomposer.DecomposeAsync(
            new Entry { Id = "sgv-patch", Type = "sgv", Mills = 1700000000000, Sgv = 120.0 }, WriteOrigin.Live);
        var service = NewEntryService("sgv-patch");

        var patched = await service.PatchEntryAsync("sgv-patch", JsonDocument.Parse(patch).RootElement);

        _context.ChangeTracker.Clear();
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-patch").Mgdl.Should().Be(150);
        patched!.GlucoseMgdl().Should().Be(150);
    }

    [Fact]
    public async Task UpdateEntryAsync_AnEditedSgvSentWithTheStaleMgdl_StoresTheEditedSgv()
    {
        await _decomposer.DecomposeAsync(
            new Entry { Id = "sgv-put", Type = "sgv", Mills = 1700000000000, Sgv = 120.0 }, WriteOrigin.Live);
        var service = NewEntryService("sgv-put");

        await service.UpdateEntryAsync(
            "sgv-put",
            new Entry { Type = "sgv", Mills = 1700000000000, Sgv = 150.0, Mgdl = 120.0 });

        _context.ChangeTracker.Clear();
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-put").Mgdl.Should().Be(150);
    }

    private EntryService NewEntryService(string id)
    {
        _context.ChangeTracker.Clear();
        var stored = SensorGlucoseMapper.ToDomainModel(_context.SensorGlucose.Single(e => e.LegacyId == id));
        var store = new Mock<IEntryStore>();
        store.Setup(s => s.GetForEditAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new EditedEntry(EntryProjection.FromSensorGlucose(stored), stored, null));
        return new EntryService(store.Object, _decomposer, Mock.Of<IEntryCache>(), Mock.Of<IDocumentProcessingService>(), TimeProvider.System, NullLogger<EntryService>.Instance);
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntry_FallsBackToMgdlWhenSgvNull()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "sgv-fallback",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = null,
            Mgdl = 110.0
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.Mgdl.Should().Be(110.0, "should fall back to Mgdl when Sgv is null");
    }

    [Theory]
    [InlineData("NONE", 4, GlucoseDirection.None)]
    [InlineData(null, 4, null)]
    [InlineData("Sideways", 4, null)]
    [InlineData("TripleUp", 1, GlucoseDirection.TripleUp)]
    [InlineData("TripleDown", 7, GlucoseDirection.TripleDown)]
    [InlineData("CGM ERROR", 4, GlucoseDirection.CgmError)]
    [InlineData("SingleUp", 4, GlucoseDirection.SingleUp)]
    [InlineData("NONE", 0, GlucoseDirection.None)]
    [InlineData("NONE", 8, GlucoseDirection.None)]
    [InlineData("NONE", 9, GlucoseDirection.None)]
    public async Task DecomposeAsync_SgvEntryWithTrend_StoresDirectionAsUploaded(
        string? direction, int trend, GlucoseDirection? expected)
    {
        var entry = new Entry
        {
            Id = "sgv-direction-as-uploaded",
            Type = "sgv",
            Mills = 1790000000000,
            Sgv = 115.0,
            Direction = direction,
            Trend = trend
        };

        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        result.UpdatedRecords.Should().BeEmpty();
        var sg = result.CreatedRecords.Should().ContainSingle().Which
            .Should().BeOfType<SensorGlucose>().Subject;
        sg.LegacyId.Should().Be("sgv-direction-as-uploaded");
        sg.Mgdl.Should().Be(115.0);
        sg.Direction.Should().Be(expected);
    }

    #endregion

    #region MBG Decomposition

    [Fact]
    public async Task DecomposeAsync_MbgEntry_CreatesMeterGlucoseWithCorrectFields()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "mbg123",
            Type = "mbg",
            Mills = 1700000000000,
            Mbg = 145.0,
            Mgdl = 140.0,
            Mmol = 8.1,
            Device = "contour-next",
            App = "xDrip",
            DataSource = "manual",
            UtcOffset = 60
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        result.UpdatedRecords.Should().BeEmpty();

        var mg = result.CreatedRecords[0].Should().BeOfType<MeterGlucose>().Subject;
        mg.LegacyId.Should().Be("mbg123");
        mg.Mills.Should().Be(1700000000000);
        mg.Mgdl.Should().Be(145.0, "Mbg should take priority over Mgdl for MBG entries");
        mg.Mmol.Should().BeApproximately(145.0 / 18.0182, 0.01);
        mg.Device.Should().Be("contour-next");
        mg.App.Should().Be("xDrip");
        mg.DataSource.Should().Be("manual");
        mg.UtcOffset.Should().Be(60);
        mg.CorrelationId.Should().Be(result.CorrelationId);
    }

    [Fact]
    public async Task DecomposeAsync_MbgEntry_FallsBackToMgdlWhenMbgNull()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "mbg-fallback",
            Type = "mbg",
            Mills = 1700000000000,
            Mbg = null,
            Mgdl = 150.0
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var mg = result.CreatedRecords[0].Should().BeOfType<MeterGlucose>().Subject;
        mg.Mgdl.Should().Be(150.0, "should fall back to Mgdl when Mbg is null");
    }

    #endregion

    #region CAL Decomposition

    [Fact]
    public async Task DecomposeAsync_CalEntry_CreatesCalibrationWithCorrectFields()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "cal123",
            Type = "cal",
            Mills = 1700000000000,
            Slope = 850.5,
            Intercept = 32100.0,
            Scale = 1.0,
            Device = "dexcom-g6",
            App = "xDrip",
            DataSource = "dexcom-connector",
            UtcOffset = -300,
            Units = "mg/dl",
            IsReadOnly = true,
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        result.UpdatedRecords.Should().BeEmpty();

        var cal = result.CreatedRecords[0].Should().BeOfType<Calibration>().Subject;
        cal.LegacyId.Should().Be("cal123");
        cal.Mills.Should().Be(1700000000000);
        cal.Slope.Should().Be(850.5);
        cal.Intercept.Should().Be(32100.0);
        cal.Scale.Should().Be(1.0);
        cal.Device.Should().Be("dexcom-g6");
        cal.App.Should().Be("xDrip");
        cal.DataSource.Should().Be("dexcom-connector");
        cal.UtcOffset.Should().Be(-300);
        cal.CorrelationId.Should().Be(result.CorrelationId);
        var served = EntryProjection.FromCalibration(cal);
        served.Units.Should().Be("mg/dl");
        served.IsReadOnly.Should().BeTrue();
    }

    #endregion

    #region Idempotency

    [Fact]
    public async Task DecomposeAsync_SameEntryTwice_UpdatesInsteadOfCreatingDuplicate()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "idempotent-test",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 120.0,
            Device = "test-device"
        };

        // Act - first call creates
        var firstResult = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);
        firstResult.CreatedRecords.Should().HaveCount(1);
        firstResult.UpdatedRecords.Should().BeEmpty();

        // Modify entry data slightly to simulate an update
        entry.Sgv = 125.0;

        // Act - second call updates
        var secondResult = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        secondResult.CreatedRecords.Should().BeEmpty();
        secondResult.UpdatedRecords.Should().HaveCount(1);

        var updated = secondResult.UpdatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        updated.LegacyId.Should().Be("idempotent-test");
        updated.Mgdl.Should().Be(125.0, "should reflect updated Sgv value");
    }

    [Fact]
    public async Task DecomposeAsync_MbgEntryTwice_UpdatesInsteadOfCreatingDuplicate()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "mbg-idempotent",
            Type = "mbg",
            Mills = 1700000000000,
            Mbg = 140.0
        };

        // Act - first call creates
        var firstResult = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);
        firstResult.CreatedRecords.Should().HaveCount(1);

        // Act - second call updates
        entry.Mbg = 145.0;
        var secondResult = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        secondResult.CreatedRecords.Should().BeEmpty();
        secondResult.UpdatedRecords.Should().HaveCount(1);
    }

    [Fact]
    public async Task DecomposeAsync_CalEntryTwice_UpdatesInsteadOfCreatingDuplicate()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "cal-idempotent",
            Type = "cal",
            Mills = 1700000000000,
            Slope = 850.0
        };

        // Act - first call creates
        var firstResult = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);
        firstResult.CreatedRecords.Should().HaveCount(1);

        // Act - second call updates
        entry.Slope = 860.0;
        var secondResult = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        secondResult.CreatedRecords.Should().BeEmpty();
        secondResult.UpdatedRecords.Should().HaveCount(1);
    }

    #endregion

    #region Unknown/Edge Cases

    [Fact]
    public async Task DecomposeAsync_UnknownType_ReturnsEmptyResult()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "unknown-type",
            Type = "foo",
            Mills = 1700000000000
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().BeEmpty();
        result.UpdatedRecords.Should().BeEmpty();
        result.CorrelationId.Should().BeNull("nothing was written under one");
        result.SkippedUnsupported.Should().Be(1);
    }

    [Fact]
    public async Task DecomposeBatchAsync_CountsAnEntryOfAnUnsupportedTypeAsSkipped()
    {
        var entries = new[]
        {
            new Entry { Id = "batch-sgv", Type = "sgv", Mills = 1700000000000, Sgv = 120.0 },
            new Entry { Id = "batch-sensor", Type = "sensor", Mills = 1700000060000 },
        };

        var result = await _decomposer.DecomposeBatchAsync(entries, WriteOrigin.Backfill);

        result.CreatedRecords.Should().ContainSingle();
        result.SkippedUnsupported.Should().Be(1);
        result.SkippedDeleted.Should().Be(0);
    }

    /// <summary>
    /// The re-import the user expects to restore a deleted reading does not, and the batch has to
    /// say so rather than finish as if it had.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_CountsAReadingTheUserDeletedAsSkipped()
    {
        var entry = new Entry { Id = "batch-deleted", Type = "sgv", Mills = 1700000000000, Sgv = 120.0 };
        await _decomposer.DecomposeBatchAsync([entry], WriteOrigin.Backfill);
        var stored = _context.SensorGlucose.Single(e => e.LegacyId == "batch-deleted");
        stored.DeletedAt = DateTime.UtcNow;
        _context.Entry(stored).Property("DeletedByUser").CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await _decomposer.DecomposeBatchAsync([entry], WriteOrigin.Backfill);

        result.CreatedRecords.Should().BeEmpty();
        result.SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task DecomposeAsync_EmptyType_ReturnsEmptyResult()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "empty-type",
            Type = "",
            Mills = 1700000000000
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().BeEmpty();
        result.UpdatedRecords.Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeAsync_NullId_StillCreatesRecord()
    {
        // Arrange - entry with no ID should still decompose (just can't deduplicate)
        var entry = new Entry
        {
            Id = null,
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 100.0
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.LegacyId.Should().BeNull();
        sg.Mgdl.Should().Be(100.0);
    }

    [Fact]
    public async Task DecomposeAsync_SgvWithMissingOptionalFields_HandlesGracefully()
    {
        // Arrange - minimal SGV entry with only required fields
        var entry = new Entry
        {
            Id = "minimal-sgv",
            Type = "sgv",
            Mills = 1700000000000,
            Mgdl = 100.0
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.Direction.Should().BeNull();
        sg.Trend.Should().BeNull();
        sg.TrendRate.Should().BeNull();
        sg.Noise.Should().BeNull();
        sg.Device.Should().BeNull();
        sg.App.Should().BeNull();
        sg.DataSource.Should().BeNull();
        sg.UtcOffset.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_TypeCaseInsensitive_HandlesSGVUpperCase()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "uppercase-sgv",
            Type = "SGV",
            Mills = 1700000000000,
            Sgv = 100.0
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        result.CreatedRecords[0].Should().BeOfType<SensorGlucose>();
    }

    #endregion

    // Note: DeleteByLegacyIdAsync now routes through the per-repo chokepoint deletes, which use
    // ExecuteUpdateAsync (unsupported by the EF Core in-memory provider), so these tests require
    // PostgreSQL and belong in integration tests.

    #region Zero and Boundary Values

    [Fact]
    public async Task DecomposeAsync_SgvWithZeroValue_CreatesRecordWithZeroMgdl()
    {
        // Arrange - glucose of 0 is technically invalid but shouldn't crash
        var entry = new Entry { Id = "zero-sgv", Type = "sgv", Mills = 1700000000000, Sgv = 0.0 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.Mgdl.Should().Be(0.0);
    }

    [Fact]
    public async Task DecomposeAsync_SgvWithNegativeValue_CreatesRecordPreservingValue()
    {
        // Arrange - negative values are invalid but decomposer shouldn't filter
        var entry = new Entry { Id = "negative-sgv", Type = "sgv", Mills = 1700000000000, Sgv = -5.0 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.Mgdl.Should().Be(-5.0);
    }

    [Fact]
    public async Task DecomposeAsync_SgvBothNullSgvAndNullMgdl_DefaultsToZero()
    {
        // Arrange - Entry.Mgdl is a non-nullable double that defaults to 0
        var entry = new Entry { Id = "both-null-sgv", Type = "sgv", Mills = 1700000000000 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.Mgdl.Should().Be(0.0, "Sgv is null and Mgdl defaults to 0");
    }

    [Fact]
    public async Task DecomposeAsync_MbgBothNullMbgAndZeroMgdl_DefaultsToZero()
    {
        // Arrange
        var entry = new Entry { Id = "both-null-mbg", Type = "mbg", Mills = 1700000000000 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var mg = result.CreatedRecords[0].Should().BeOfType<MeterGlucose>().Subject;
        mg.Mgdl.Should().Be(0.0);
    }

    [Fact]
    public async Task DecomposeAsync_CalWithAllNullOptionalFields_CreatesMinimalCalibration()
    {
        // Arrange - calibration with no slope/intercept/scale
        var entry = new Entry { Id = "minimal-cal", Type = "cal", Mills = 1700000000000 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var cal = result.CreatedRecords[0].Should().BeOfType<Calibration>().Subject;
        cal.Slope.Should().BeNull();
        cal.Intercept.Should().BeNull();
        cal.Scale.Should().BeNull();
        cal.Device.Should().BeNull();
        cal.App.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_SgvWithVeryHighGlucose_PreservesValue()
    {
        // Arrange - HI reading on Dexcom is often 400+
        var entry = new Entry { Id = "hi-sgv", Type = "sgv", Mills = 1700000000000, Sgv = 400.0 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.Mgdl.Should().Be(400.0);
    }

    [Fact]
    public async Task DecomposeAsync_SgvWithZeroMills_PreservesTimestamp()
    {
        // Arrange
        var entry = new Entry { Id = "zero-mills", Type = "sgv", Mills = 0, Sgv = 100.0 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var sg = result.CreatedRecords[0].Should().BeOfType<SensorGlucose>().Subject;
        sg.Mills.Should().Be(0);
    }

    #endregion

    #region Type Matching Edge Cases

    [Fact]
    public async Task DecomposeAsync_TypeWithLeadingTrailingSpaces_DoesNotMatch()
    {
        // Arrange - code does ToLowerInvariant but no Trim()
        var entry = new Entry { Id = "padded-type", Type = " sgv ", Mills = 1700000000000, Sgv = 100.0 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert - " sgv " != "sgv" so it's treated as unknown
        result.CreatedRecords.Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeAsync_TypeMixedCase_MBG_HandlesCaseInsensitively()
    {
        // Arrange
        var entry = new Entry { Id = "mixedcase-mbg", Type = "MBG", Mills = 1700000000000, Mbg = 140.0 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        result.CreatedRecords[0].Should().BeOfType<MeterGlucose>();
    }

    [Fact]
    public async Task DecomposeAsync_TypeMixedCase_CAL_HandlesCaseInsensitively()
    {
        // Arrange
        var entry = new Entry { Id = "mixedcase-cal", Type = "Cal", Mills = 1700000000000, Slope = 800.0 };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        result.CreatedRecords[0].Should().BeOfType<Calibration>();
    }

    #endregion

    #region Idempotency Preserves ID

    [Fact]
    public async Task DecomposeAsync_IdempotentUpdate_PreservesOriginalV4Id()
    {
        // Arrange
        var entry = new Entry { Id = "preserve-id-test", Type = "sgv", Mills = 1700000000000, Sgv = 100.0 };

        // Act
        var firstResult = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);
        var originalId = firstResult.CreatedRecords.OfType<SensorGlucose>().Single().Id;

        entry.Sgv = 110.0;
        var secondResult = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);
        var updatedId = secondResult.UpdatedRecords.OfType<SensorGlucose>().Single().Id;

        // Assert - the V4 ID should be preserved across updates
        updatedId.Should().Be(originalId);
    }

    [Fact]
    public async Task DecomposeAsync_MultipleNullIdEntries_CreatesDistinctRecords()
    {
        // Arrange - two entries with null IDs cannot be deduplicated
        var entry1 = new Entry { Id = null, Type = "sgv", Mills = 1700000000000, Sgv = 100.0 };
        var entry2 = new Entry { Id = null, Type = "sgv", Mills = 1700000001000, Sgv = 110.0 };

        // Act
        var result1 = await _decomposer.DecomposeAsync(entry1, WriteOrigin.Live);
        var result2 = await _decomposer.DecomposeAsync(entry2, WriteOrigin.Live);

        // Assert - both should create, neither should update
        result1.CreatedRecords.Should().HaveCount(1);
        result2.CreatedRecords.Should().HaveCount(1);
        result1.UpdatedRecords.Should().BeEmpty();
        result2.UpdatedRecords.Should().BeEmpty();
    }

    #endregion

    #region Direction Parsing

    [Theory]
    [InlineData("flat", GlucoseDirection.Flat)]
    [InlineData("FLAT", GlucoseDirection.Flat)]
    [InlineData("singleup", GlucoseDirection.SingleUp)]
    [InlineData("SINGLEDOWN", GlucoseDirection.SingleDown)]
    public void ParseDirection_CaseInsensitive_MapsCorrectly(string input, GlucoseDirection expected)
    {
        SensorGlucoseWireFields.ParseDirection(input).Should().Be(expected);
    }

    [Fact]
    public void ParseDirection_WhitespaceOnly_ReturnsNull()
    {
        SensorGlucoseWireFields.ParseDirection("   ").Should().BeNull();
    }

    #endregion

    #region Glucose Processing from AdditionalProperties

    [Fact]
    public async Task DecomposeAsync_SgvEntryWithGlucoseProcessing_ResolvesProcessingType()
    {
        // Arrange - "glucoseProcessing" arrives as a string in AdditionalProperties
        var entry = new Entry
        {
            Id = "gp_test_1",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 120.0,
            Mgdl = 120.0,
            Device = "xDrip-DexcomG5",
            AdditionalProperties = new Dictionary<string, object>
            {
                ["glucoseProcessing"] = "Smoothed"
            }
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var sg = result.CreatedRecords[0] as SensorGlucose;
        sg!.GlucoseProcessing.Should().Be(GlucoseProcessing.Smoothed);
        sg.SmoothedMgdl.Should().Be(120.0);
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntryWithQuality_StoresQualityAndSensorStatus()
    {
        var entry = new Entry
        {
            Id = "quality_test_1",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 76.0,
            Quality = "invalid",
            SensorStatus = "G7:Errors/info2",
        };

        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        var sg = result.CreatedRecords[0] as SensorGlucose;
        sg!.Quality.Should().Be(SensorGlucoseQuality.Invalid);
        sg.SensorStatus.Should().Be("G7:Errors/info2");
        EntryProjection.FromSensorGlucose(sg).Quality.Should().Be("invalid", "a v1 reader gets back the key as it sent it");
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntryWithAnOverlongStatus_StoresItCutAndServesItWhole()
    {
        var status = new string('x', 70);
        var entry = new Entry { Id = "quality_test_3", Type = "sgv", Mills = 1700000000000, Sgv = 76.0, SensorStatus = status };

        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        var sg = (SensorGlucose)result.CreatedRecords[0];
        sg.SensorStatus.Should().Be(new string('x', 64));
        EntryProjection.FromSensorGlucose(sg).SensorStatus.Should().Be(status);
    }

    [Theory]
    [InlineData("Broken")]
    [InlineData("7")]
    [InlineData("2")]
    public async Task DecomposeAsync_SgvEntryWithUnknownQuality_KeepsTheReadingWithoutIt(string quality)
    {
        var entry = new Entry
        {
            Id = "quality_test_2",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 120.0,
            Quality = quality,
        };

        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        var sg = result.CreatedRecords[0] as SensorGlucose;
        sg!.Mgdl.Should().Be(120.0);
        sg.Quality.Should().BeNull();
        EntryProjection.FromSensorGlucose(sg).Quality.Should().Be(quality);
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntryWithSmoothedAndUnsmoothed_ResolvesAllFields()
    {
        // Arrange - both smoothed and unsmoothed provided
        var entry = new Entry
        {
            Id = "gp_test_2",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 120.0,
            Mgdl = 120.0,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["glucoseProcessing"] = "Smoothed",
                ["smoothedMgdl"] = 118.0,
                ["unsmoothedMgdl"] = 125.0
            }
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var sg = result.CreatedRecords[0] as SensorGlucose;
        sg!.GlucoseProcessing.Should().Be(GlucoseProcessing.Smoothed);
        sg.SmoothedMgdl.Should().Be(118.0);
        sg.UnsmoothedMgdl.Should().Be(125.0);
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntryWithJsonElementValues_ExtractsCorrectly()
    {
        // Arrange - simulate System.Text.Json deserialization where values are JsonElements
        var entry = new Entry
        {
            Id = "gp_test_json",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 120.0,
            Mgdl = 120.0,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["glucoseProcessing"] = JsonDocument.Parse("\"Smoothed\"").RootElement,
                ["smoothedMgdl"] = JsonDocument.Parse("118.5").RootElement,
                ["unsmoothedMgdl"] = JsonDocument.Parse("125.3").RootElement
            }
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var sg = result.CreatedRecords[0] as SensorGlucose;
        sg!.GlucoseProcessing.Should().Be(GlucoseProcessing.Smoothed);
        sg.SmoothedMgdl.Should().Be(118.5);
        sg.UnsmoothedMgdl.Should().Be(125.3);
    }

    [Fact]
    public async Task DecomposeAsync_SgvEntryWithNoAdditionalProperties_LeavesProcessingNull()
    {
        // Arrange
        var entry = new Entry
        {
            Id = "gp_test_none",
            Type = "sgv",
            Mills = 1700000000000,
            Sgv = 120.0
        };

        // Act
        var result = await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        // Assert
        var sg = result.CreatedRecords[0] as SensorGlucose;
        sg!.GlucoseProcessing.Should().BeNull();
        sg.SmoothedMgdl.Should().BeNull();
        sg.UnsmoothedMgdl.Should().BeNull();
    }

    #endregion

    #region Static Mapping Methods

    [Theory]
    [InlineData("Flat", GlucoseDirection.Flat)]
    [InlineData("SingleUp", GlucoseDirection.SingleUp)]
    [InlineData("SingleDown", GlucoseDirection.SingleDown)]
    [InlineData("DoubleUp", GlucoseDirection.DoubleUp)]
    [InlineData("DoubleDown", GlucoseDirection.DoubleDown)]
    [InlineData("FortyFiveUp", GlucoseDirection.FortyFiveUp)]
    [InlineData("FortyFiveDown", GlucoseDirection.FortyFiveDown)]
    [InlineData("NOT COMPUTABLE", GlucoseDirection.NotComputable)]
    [InlineData("RATE OUT OF RANGE", GlucoseDirection.RateOutOfRange)]
    [InlineData("NONE", GlucoseDirection.None)]
    [InlineData("NotComputable", GlucoseDirection.NotComputable)]
    [InlineData("RateOutOfRange", GlucoseDirection.RateOutOfRange)]
    [InlineData("None", GlucoseDirection.None)]
    public void ParseDirection_KnownValues_MapsCorrectly(string input, GlucoseDirection expected)
    {
        SensorGlucoseWireFields.ParseDirection(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("TripleUp", GlucoseDirection.TripleUp, GlucoseTrend.DoubleUp)]
    [InlineData("TripleDown", GlucoseDirection.TripleDown, GlucoseTrend.DoubleDown)]
    [InlineData("CGM ERROR", GlucoseDirection.CgmError, GlucoseTrend.NotComputable)]
    [InlineData("RATE OUT OF RANGE", GlucoseDirection.RateOutOfRange, GlucoseTrend.RateOutOfRange)]
    [InlineData("NONE", GlucoseDirection.None, GlucoseTrend.None)]
    public void AnUploadedDirection_IsStoredWithTheNumberOfItsNearestTrend(
        string input, GlucoseDirection expected, GlucoseTrend trend)
    {
        var reading = EntryDecomposer.MapToSensorGlucose(new Entry { Type = "sgv", Mgdl = 120, Direction = input }, null);

        reading.Direction.Should().Be(expected);
        reading.Trend.Should().Be(trend);
    }

    [Fact]
    public void ParseDirection_Null_ReturnsNull()
    {
        SensorGlucoseWireFields.ParseDirection(null).Should().BeNull();
    }

    [Fact]
    public void ParseDirection_EmptyString_ReturnsNull()
    {
        SensorGlucoseWireFields.ParseDirection("").Should().BeNull();
    }

    [Fact]
    public void ParseDirection_UnknownValue_ReturnsNull()
    {
        SensorGlucoseWireFields.ParseDirection("INVALID_DIRECTION").Should().BeNull();
    }

    #endregion
}
