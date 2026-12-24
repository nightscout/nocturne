using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

public class EntryDecomposerBatchTests : IDisposable
{
    private readonly NocturneDbContext _context;
    private readonly Mock<ISensorGlucoseRepository> _sgRepoMock;
    private readonly Mock<IMeterGlucoseRepository> _mgRepoMock;
    private readonly Mock<ICalibrationRepository> _calRepoMock;
    private readonly IGlucoseProcessingResolver _glucoseResolver;
    private readonly Mock<IPatientDeviceStamper> _stamperMock = new();
    private readonly Mock<IDecomposedEntryKeys> _keysMock = new();
    private readonly EntryDecomposer _decomposer;

    public EntryDecomposerBatchTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

        _sgRepoMock = new Mock<ISensorGlucoseRepository>();
        _mgRepoMock = new Mock<IMeterGlucoseRepository>();
        _calRepoMock = new Mock<ICalibrationRepository>();

        _sgRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HeldLegacyIds.None);
        _mgRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HeldLegacyIds.None);
        _calRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HeldLegacyIds.None);

        // BulkUpsertAsync returns the input records
        _sgRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<SensorGlucose> records, WriteOrigin origin, CancellationToken _) => [.. records]);
        _mgRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<MeterGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<MeterGlucose> records, WriteOrigin origin, CancellationToken _) => [.. records]);
        _calRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<Calibration>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Calibration> records, WriteOrigin origin, CancellationToken _) => [.. records]);

        var mockConfigProvider = new Mock<IGlucoseProcessingConfigProvider>();
        mockConfigProvider.Setup(x => x.GetSourceDefaultsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<GlucoseProcessingSourceDefault>());
        mockConfigProvider.Setup(x => x.GetPreferredProcessingAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((GlucoseProcessing?)null);
        _glucoseResolver = new GlucoseProcessingResolver(mockConfigProvider.Object);

        _decomposer = CreateDecomposer(new TestAuditActor());
    }

    private EntryDecomposer CreateDecomposer(IAuditContext auditContext) =>
        EntryDecomposerDoubles.Build(
            _sgRepoMock.Object,
            _mgRepoMock.Object,
            _calRepoMock.Object,
            _glucoseResolver,
            _stamperMock.Object,
            auditContext,
            _keysMock.Object);

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task DecomposeBatchAsync_PartitionsByType_CallsBulkCreate()
    {
        // Arrange — 2 sgv + 1 mbg + 1 cal
        var entries = new List<Entry>
        {
            new() { Id = "sgv1", Type = "sgv", Mills = 1700000000000, Sgv = 120.0 },
            new() { Id = "sgv2", Type = "sgv", Mills = 1700000001000, Sgv = 130.0 },
            new() { Id = "mbg1", Type = "mbg", Mills = 1700000002000, Mbg = 140.0 },
            new() { Id = "cal1", Type = "cal", Mills = 1700000003000, Slope = 850.0 },
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(entries, WriteOrigin.Live);

        // Assert — correct partition sizes
        _sgRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<SensorGlucose>>(list => list.Count() == 2),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        _mgRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<MeterGlucose>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        _calRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<Calibration>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        result.CreatedRecords.Should().HaveCount(4);
        result.CorrelationId.Should().NotBeNull();
    }

    [Fact]
    public async Task DecomposeBatchAsync_EmptyBatch_NoRepositoryCalls()
    {
        // Act
        var result = await _decomposer.DecomposeBatchAsync([], WriteOrigin.Live);

        // Assert
        _sgRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mgRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<MeterGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _calRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<Calibration>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

        result.CreatedRecords.Should().BeEmpty();
        result.CorrelationId.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeBatchAsync_GivesEachEntryItsOwnCorrelationId()
    {
        var entries = new List<Entry>
        {
            new() { Id = "sgv1", Type = "sgv", Mills = 1700000000000, Sgv = 100.0 },
            new() { Id = "sgv2", Type = "sgv", Mills = 1700000001000, Sgv = 110.0 },
            new() { Id = "mbg1", Type = "mbg", Mills = 1700000002000, Mbg = 120.0 },
        };

        var result = await _decomposer.DecomposeBatchAsync(entries, WriteOrigin.Live);

        var records = result.CreatedRecords.OfType<IV4Record>().ToList();
        records.Should().HaveCount(3);
        records.Should().OnlyContain(r => r.CorrelationId.HasValue && r.CorrelationId != Guid.Empty);
        records.Select(r => r.CorrelationId).Should().OnlyHaveUniqueItems("entries are separate source records");
        result.CorrelationId.Should().Be(records.Single(r => r.LegacyId == "sgv1").CorrelationId);
    }

    /// <summary>
    /// Every entry <em>create</em> reaches this method — v1 and v3 normalize a lone entry object
    /// into a one-element array before calling <c>EntryService.CreateEntriesAsync</c> — so it
    /// carries uploader ingestion (Loop, AAPS, xDrip, connectors, the demo/dev seeder) at CGM
    /// sample rate. Those writes are deliberately not a human mutation trail: the audit
    /// interceptor drops system-attributed saves, and their provenance lives on the records'
    /// own <c>data_source</c>. Only <c>DecomposeAsync</c> — reached solely from
    /// <c>EntryService.UpdateEntryAsync</c>, a genuine per-entry edit — keeps caller attribution.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_WritesUnderSystemAttribution()
    {
        var auditContext = new AuditContext
        {
            SubjectId = Guid.NewGuid(), AuthType = "ApiKey", SubjectName = "uploader",
        };
        var decomposer = CreateDecomposer(auditContext);

        var attributionDuringBulkCreate = new List<(bool IsSystem, Guid? SubjectId)>();
        void Capture() => attributionDuringBulkCreate.Add((auditContext.IsSystem, auditContext.SubjectId));

        _sgRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(Capture)
            .ReturnsAsync((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => [.. records]);
        _mgRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<MeterGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(Capture)
            .ReturnsAsync((IEnumerable<MeterGlucose> records, WriteOrigin _, CancellationToken _) => [.. records]);
        _calRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<Calibration>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(Capture)
            .ReturnsAsync((IEnumerable<Calibration> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var entries = new List<Entry>
        {
            new() { Id = "sgv1", Type = "sgv", Mills = 1700000000000, Sgv = 120.0 },
            new() { Id = "mbg1", Type = "mbg", Mills = 1700000002000, Mbg = 140.0 },
            new() { Id = "cal1", Type = "cal", Mills = 1700000003000, Slope = 850.0 },
        };

        await decomposer.DecomposeBatchAsync(entries, WriteOrigin.Live);

        attributionDuringBulkCreate.Should().HaveCount(3)
            .And.OnlyContain(a => a.IsSystem && a.SubjectId == null);

        auditContext.IsSystem.Should().BeFalse();
        auditContext.SubjectName.Should().Be("uploader");
    }

    /// <summary>
    /// Device attribution matches on each record's own <see cref="IDeviceAttributed.DataSource"/> —
    /// the batch source argument is only the fallback for records that carry none — so a batch
    /// mixing sources must reach the stamper with every record's source intact.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_StampsRecordsCarryingTheirOwnDataSource()
    {
        // Arrange
        var stamped = new List<IDeviceAttributed>();
        _stamperMock
            .Setup(s => s.StampAsync(
                It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
                It.IsAny<IReadOnlyList<DeviceCategory>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<IDeviceAttributed> records, IReadOnlyList<DeviceCategory> _, string? _, CancellationToken _) =>
                stamped.AddRange(records))
            .Returns(Task.CompletedTask);

        var entries = new List<Entry>
        {
            new() { Id = "sgv1", Type = "sgv", Mills = 1700000000000, Sgv = 120.0, DataSource = DataSources.DexcomConnector },
            new() { Id = "sgv2", Type = "sgv", Mills = 1700000001000, Sgv = 130.0, DataSource = DataSources.LibreConnector },
            new() { Id = "mbg1", Type = "mbg", Mills = 1700000002000, Mbg = 140.0, DataSource = DataSources.GlookoConnector },
        };

        // Act
        await _decomposer.DecomposeBatchAsync(entries, WriteOrigin.Live);

        // Assert
        stamped.Select(r => r.DataSource).Should().BeEquivalentTo(
            [DataSources.DexcomConnector, DataSources.LibreConnector, DataSources.GlookoConnector]);
    }

    [Fact]
    public async Task DecomposeBatchAsync_SkipsUnknownEntryTypes()
    {
        // Arrange — includes an unknown type "rawbg"
        var entries = new List<Entry>
        {
            new() { Id = "sgv1", Type = "sgv", Mills = 1700000000000, Sgv = 100.0 },
            new() { Id = "rawbg1", Type = "rawbg", Mills = 1700000001000 },
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(entries, WriteOrigin.Live);

        // Assert — only 1 sgv, rawbg skipped
        _sgRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<SensorGlucose>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mgRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<MeterGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _calRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<Calibration>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

        result.CreatedRecords.Should().HaveCount(1);
    }

    /// <summary>
    /// An uploader other than the Nightscout connector naming a stored reading that has no legacy id
    /// by its uuid's 24-hex prefix is skipped as that reading's echo. Such a reading is often a
    /// connector's, keyed by its sync key alone; taking the id onto it would rewrite its source and
    /// sync key, and the connector's next poll would store it again.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_SkipsAnUploadNamingAReadingWithNoLegacyIdAndLeavesItsKeys()
    {
        var unkeyed = new SensorGlucose
        {
            Id = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f"), LegacyId = null,
            DataSource = "dexcom-connector", SyncIdentifier = "dexcom-7f3c2a91",
        };
        var unkeyedWireId = MongoObjectId.FromGuid(unkeyed.Id);
        _sgRepoMock
            .Setup(x => x.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([unkeyed]);
        _sgRepoMock
            .Setup(x => x.FindUnkeyedOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UnkeyedOwnId(unkeyedWireId, WriteBackMaySend: false)]);
        List<SensorGlucose>? written = null;
        _sgRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => written = [.. records])
            .ReturnsAsync((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => [.. records]);

        await _decomposer.DecomposeBatchAsync(
        [
            new Entry { Id = unkeyedWireId, Type = "sgv", Mills = 1700000000000, Sgv = 120.0, DataSource = "xdrip" },
            new Entry { Id = "dexcom_7f3c2a91", Type = "sgv", Mills = 1700000001000, Sgv = 130.0 },
        ], WriteOrigin.Live);

        written!.Select(r => r.LegacyId).Should().Equal("dexcom_7f3c2a91");
        _sgRepoMock.Verify(
            x => x.AdoptOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>A reading adopted from its written-back copy is keyed by the prefix of its own uuid.</summary>
    [Fact]
    public async Task DecomposeBatchAsync_TakesAnUploadUnderTheServedIdOfAReadingKeyedByIt()
    {
        var id = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f");
        var servedId = MongoObjectId.FromGuid(id);
        _sgRepoMock
            .Setup(x => x.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SensorGlucose { Id = id, LegacyId = servedId, Mgdl = 120 }]);
        List<SensorGlucose> written = [];
        _sgRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => written.AddRange(records))
            .ReturnsAsync((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => [.. records]);

        await _decomposer.DecomposeBatchAsync(
            [new Entry { Id = servedId, Type = "sgv", Mills = 1700000000000, Sgv = 134, DataSource = "xdrip" }], WriteOrigin.Live);

        written.Select(r => (r.LegacyId, r.Mgdl)).Should().Equal((servedId, 134d));
    }

    /// <summary>
    /// A Nightscout write-back round trip: the connector pulls back what write-back sent. A record
    /// without a legacy id comes back under its uuid's 24-hex prefix, which the stored record takes
    /// as its legacy id before the bulk upsert, so the copy updates it instead of landing beside it.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_UpsertsThePullBackOfAWrittenBackRecordThatHasNoLegacyIdOntoIt()
    {
        using var pull = NightscoutPull.Begin();
        var unkeyedWireId = MongoObjectId.FromGuid(Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f"));
        List<SensorGlucose>? written = null;
        _sgRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => written = [.. records])
            .ReturnsAsync((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => [.. records]);

        _sgRepoMock
            .Setup(x => x.FindUnkeyedOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UnkeyedOwnId(unkeyedWireId, WriteBackMaySend: false)]);
        _sgRepoMock
            .Setup(x => x.AdoptOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SensorGlucose { LegacyId = unkeyedWireId }]);

        var entries = new List<Entry>
        {
            new() { Id = unkeyedWireId, Type = "sgv", Mills = 1700000000000, Sgv = 120.0, DataSource = DataSources.NightscoutConnector },
            new() { Id = "dexcom_7f3c2a91", Type = "sgv", Mills = 1700000001000, Sgv = 130.0 },
        };

        await _decomposer.DecomposeBatchAsync(entries, WriteOrigin.Live);

        _sgRepoMock.Verify(x => x.AdoptOwnIdsAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { unkeyedWireId })),
            It.IsAny<CancellationToken>()), Times.Once);
        written!.Select(r => r.LegacyId).Should().Equal(unkeyedWireId, "dexcom_7f3c2a91");
    }

    /// <summary>
    /// An id the server minted for an id-less upload names no stored uuid, so it costs no lookup.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_SkipsTheEchoLookupForAServerMintedId()
    {
        _sgRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => [.. records]);

        await _decomposer.DecomposeBatchAsync(
            [new Entry { Id = MongoObjectId.NewObjectId(), Type = "sgv", Mills = 1700000000000, Sgv = 120.0 }],
            WriteOrigin.Live);

        _sgRepoMock.Verify(
            x => x.AdoptOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _sgRepoMock.Verify(
            x => x.ResolveUuidLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private const long At = 1_780_000_000_000;

    private void Hold(params string[] legacyIds)
    {
        var held = new HashSet<string>(legacyIds, StringComparer.Ordinal);
        _sgRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                new HeldLegacyIds(ids.Where(held.Contains).ToHashSet(StringComparer.Ordinal), new HashSet<string>()));
        _sgRepoMock
            .Setup(x => x.GetDeletedLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());
    }

    /// <summary>The rows of <paramref name="source"/> under the held ids keep <paramref name="sent"/>.</summary>
    private void Sent(string source, string? sent) =>
        _sgRepoMock
            .Setup(x => x.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, string _, CancellationToken _) =>
                [.. ids.Select(id => new WriteBackSendable(id, source, sent))]);

    private List<SensorGlucose> CaptureWritten()
    {
        var written = new List<SensorGlucose>();
        _sgRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => written.AddRange(records))
            .ReturnsAsync((IEnumerable<SensorGlucose> records, WriteOrigin _, CancellationToken _) => [.. records]);
        return written;
    }

    private void VerifyNothingDeleted()
    {
        _sgRepoMock.Verify(
            x => x.InvalidateAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _sgRepoMock.Verify(
            x => x.StoreDeletedAsync(It.IsAny<IReadOnlyCollection<SensorGlucose>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>An uploader's <c>isValid: false</c> of a reading it read back deletes it, echo or not.</summary>
    [Fact]
    public async Task AnUploadersInvalidEchoOfAReading_DeletesIt()
    {
        var unkeyed = new SensorGlucose { Id = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f"), LegacyId = null, DataSource = "dexcom-connector" };
        _sgRepoMock
            .Setup(x => x.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([unkeyed]);
        Hold();

        await _decomposer.DecomposeBatchAsync(
            [new Entry { Id = MongoObjectId.FromGuid(unkeyed.Id), Type = "sgv", Mills = At, Sgv = 120.0, IsValid = false }],
            WriteOrigin.Live);

        _sgRepoMock.Verify(
            x => x.InvalidateAsync(
                It.Is<IReadOnlyCollection<string>>(ids => ids.Count == 0),
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { unkeyed.Id })),
                WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>A pull's <c>isValid: false</c> of a document Nocturne holds nothing of is stored deleted, as any upload's is.</summary>
    [Fact]
    public async Task APulledInvalidDocument_IsStoredDeleted()
    {
        Hold();
        var written = CaptureWritten();

        using (NightscoutPull.Begin())
            await _decomposer.DecomposeBatchAsync(
                [new Entry { Id = "entry-new", Type = "sgv", Mills = At, Sgv = 120.0, IsValid = false }], WriteOrigin.Live);

        _sgRepoMock.Verify(
            x => x.StoreDeletedAsync(
                It.Is<IReadOnlyCollection<SensorGlucose>>(rows => rows.Single().LegacyId == "entry-new"), It.IsAny<CancellationToken>()),
            Times.Once);
        written.Should().BeEmpty();
    }

    /// <summary>The echo of a send writes nothing, whatever it says of its validity.</summary>
    [Fact]
    public async Task APulledInvalidEcho_DeletesNothing()
    {
        Hold("entry-1");
        Sent("xdrip", sent: null);
        var written = CaptureWritten();

        using (NightscoutPull.Begin())
            await _decomposer.DecomposeBatchAsync(
                [new Entry { Id = "entry-1", Type = "sgv", Mills = At, Sgv = 120.0, IsValid = false }], WriteOrigin.Live);

        VerifyNothingDeleted();
        written.Should().BeEmpty();
    }

    /// <summary>
    /// A pulled copy of a reading write-back sent, which is none of the documents it sent, is an edit made
    /// upstream: it is written under the reading's own source, and kept as what the reading matches upstream,
    /// with whether upstream had accepted a send of it.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AnUpstreamEditOfASentReading_IsWrittenUnderItsSource_AndKeptAsWhatUpstreamHolds(bool accepted, bool import)
    {
        var now = DateTimeOffset.UtcNow;
        var sentDocument = new Entry { Id = "entry-1", Type = "sgv", Mills = At, Sgv = 120.0 };
        Hold("entry-1");
        Sent("xdrip", accepted
            ? WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(sentDocument)], now)
            : WriteBackFingerprint.Sending(null, [WriteBackFingerprint.Of(sentDocument)], now, "replaced-upstream"));
        var written = CaptureWritten();
        var edited = new Entry { Id = "entry-1", Type = "sgv", Mills = At, Sgv = 150.0, DataSource = DataSources.NightscoutConnector };

        using (import ? NightscoutImport.Begin() : NightscoutPull.Begin())
            await _decomposer.DecomposeBatchAsync([edited], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Should().Match<SensorGlucose>(r => r.LegacyId == "entry-1" && r.DataSource == "xdrip");
        _keysMock.Verify(
            x => x.RecordAppliedAsync(
                It.Is<IReadOnlyList<WriteBackSentRecord>>(records => records.Single().LegacyId == "entry-1"
                    && records.Single().Documents.SequenceEqual(new[] { WriteBackFingerprint.Of(edited) })
                    && records.Single().RecordAccepted == accepted),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>An import that meets the copy write-back sent writes nothing, so a later edit made in Nocturne stays.</summary>
    [Fact]
    public async Task AnImportedCopyOfASentReading_Unchanged_WritesNothing()
    {
        var sentDocument = new Entry { Id = "entry-1", Type = "sgv", Mills = At, Sgv = 120.0 };
        Hold("entry-1");
        Sent("xdrip", WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(sentDocument)], DateTimeOffset.UtcNow));
        var written = CaptureWritten();

        using (NightscoutImport.Begin())
            await _decomposer.DecomposeBatchAsync([sentDocument], WriteOrigin.Backfill);

        written.Should().BeEmpty();
    }

    /// <summary>
    /// An import deletes no stored reading. The invalidation of one write-back sent is not kept as applied, so
    /// the next pull meets it as an edit and settles it.
    /// </summary>
    [Fact]
    public async Task AnImportedInvalidEditOfASentReading_DeletesNothing_AndIsNotKeptAsApplied()
    {
        Hold("entry-1");
        Sent("xdrip", WriteBackFingerprint.Accepted(
            null, [WriteBackFingerprint.Of(new Entry { Id = "entry-1", Type = "sgv", Mills = At, Sgv = 120.0 })], DateTimeOffset.UtcNow));
        _sgRepoMock
            .Setup(x => x.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = "entry-1", DataSource = "xdrip" }]);
        var written = CaptureWritten();

        using (NightscoutImport.Begin())
            await _decomposer.DecomposeBatchAsync(
                [new Entry { Id = "entry-1", Type = "sgv", Mills = At, Sgv = 120.0, IsValid = false }], WriteOrigin.Backfill);

        VerifyNothingDeleted();
        written.Should().BeEmpty();
        _keysMock.Verify(
            x => x.RecordAppliedAsync(It.Is<IReadOnlyList<WriteBackSentRecord>>(r => r.Count > 0), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task APulledCopyIsReadAsTheEchoOfASendOrTheUpstreamsOwn_AndAnUploadAsNeither()
    {
        Hold("entry-1");
        Sent("xdrip", sent: null);
        var echo = new Entry { Id = "entry-1", Type = "sgv", Mills = At, Sgv = 120.0 };
        var unsent = new Entry { Id = "entry-2", Type = "sgv", Mills = At, Sgv = 130.0 };

        (await _decomposer.ReadPulledCopiesAsync([echo, unsent])).Should().BeEmpty();
        _sgRepoMock.Verify(
            x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);

        IReadOnlyDictionary<Entry, PulledCopy> copies;
        using (NightscoutPull.Begin())
            copies = await _decomposer.ReadPulledCopiesAsync([echo, unsent]);

        copies.Should().HaveCount(2);
        copies[echo].Should().Be(PulledCopy.Echo);
        copies[unsent].Should().Be(PulledCopy.Unsent);
        _sgRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>A reading's echo is looked for only among the readings of its own type.</summary>
    [Fact]
    public async Task AnUploadsServedIdIsLookedUpOnlyInItsOwnTypesTable()
    {
        _mgRepoMock
            .Setup(x => x.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await _decomposer.DecomposeBatchAsync(
            [new Entry { Id = MongoObjectId.FromGuid(Guid.CreateVersion7()), Type = "mbg", Mills = At, Mbg = 120.0 }],
            WriteOrigin.Live);

        _mgRepoMock.Verify(
            x => x.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        _sgRepoMock.Verify(
            x => x.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
