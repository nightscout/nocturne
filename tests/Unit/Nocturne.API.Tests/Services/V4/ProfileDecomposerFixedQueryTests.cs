using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A profile batch costs the same calls on its stores whatever its size: the five tables and the two
/// followers are doubles, and the calls a batch of one document and of fifty make are counted.
/// </summary>
/// <remarks>
/// A mock-level count cannot see a store's own statements; the upserts and the sibling reads are
/// capped per call against PostgreSQL in <c>EntryAndProfileBatchReadsTests</c>. Two followers run a
/// statement per item they are handed rather than per batch: the Loop stamp, once per changed
/// settings start, since <c>StampLoopClosedLoopAsync</c> stamps only to the next settings version; and
/// the temp-basal re-resolution, once per profile name it refreshes.
/// </remarks>
public class ProfileDecomposerFixedQueryTests
{
    private readonly List<Mock> _doubles = [];
    private Mock<ITherapySettingsRepository> _therapy = null!;
    private readonly Mock<IProfileMoveStamper> _moves = MoveStamperTestDeps.Inert();
    private Dictionary<string, IReadOnlyList<TherapySettings>> _stored = [];

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ABatchOfFiftyDocumentsCostsWhatABatchOfOneCosts(int stores)
    {
        var one = await CallsAsync(Batch(1, stores));
        var fifty = await CallsAsync(Batch(50, stores));

        fifty.Should().Be(one, "a batch of profile documents reads and writes each store a fixed number of times");
        one.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task APostedBatchReadsItsStoredRowsOnce()
    {
        var batch = StoredBatch(3);

        await Decomposer().DecomposeBatchAsync(batch, WriteOrigin.Live);

        DocumentRowReads().Should().Be(1, "the moves, the saved-back check and the write share one read");
    }

    [Fact]
    public async Task ABatchAsksWhichOfItsStoresAUserDeletedOnce()
    {
        await Decomposer().DecomposeBatchAsync(Batch(5, 2), WriteOrigin.Live);

        _therapy.Verify(r => r.GetHeldLegacyIdsAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.Count == 10), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ABatchOfStoredDocumentsAsksNoRepositoryWhichAUserDeleted()
    {
        await Decomposer().DecomposeBatchAsync(StoredBatch(3), WriteOrigin.Live);

        _therapy.Verify(r => r.GetHeldLegacyIdsAsync(
            It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AReplacedBatchReadsItsStoredRowsOnce()
    {
        var batch = StoredBatch(3);

        await Decomposer().ReplaceBatchAsync(batch, WriteOrigin.Live, RemoteControlStamp.Received);

        DocumentRowReads().Should().Be(1, "the replace and the saved-back check share the rows it read");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchWithAnInvalidDocumentReadsItsStoredRowsOnce(bool replace)
    {
        var batch = StoredBatch(3);
        batch[0].IsValid = false;
        var decomposer = Decomposer();

        var result = replace
            ? await decomposer.ReplaceBatchAsync(batch, WriteOrigin.Live, RemoteControlStamp.Received)
            : await decomposer.DecomposeBatchAsync(batch, WriteOrigin.Live);

        DocumentRowReads().Should().Be(1, "settling the invalid document and writing the rest share one read");
        _therapy.Verify(r => r.DeleteByLegacyIdPrefixAsync($"{batch[0].Id}:", WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _therapy.Verify(r => r.BulkUpsertByLegacyIdAsync(
            It.Is<IReadOnlyList<TherapySettings>>(rows => rows.Count == 2), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        result.Should().NotBeNull();
    }

    [Fact]
    public async Task AReplacedDocumentBeginsItsMoveOnce()
    {
        var batch = StoredBatch(1);

        await Decomposer().ReplaceBatchAsync(batch, WriteOrigin.Live, RemoteControlStamp.Received);

        _moves.Verify(m => m.BeforeWriteAsync(It.IsAny<TherapySettings>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private int DocumentRowReads() =>
        _therapy.Invocations.Count(i =>
            i.Method.Name == nameof(ITherapySettingsRepository.GetDocumentRowsAsync)
            && i.Method.GetParameters()[0].ParameterType == typeof(IReadOnlyCollection<string>));

    /// <summary>A batch of documents already stored, each carrying remote-control fields a registration served.</summary>
    private List<Profile> StoredBatch(int size)
    {
        var batch = Batch(size, 1);
        foreach (var profile in batch)
        {
            profile.DeviceToken = "token";
            _stored[profile.Id!] = [new TherapySettings { LegacyId = $"{profile.Id}:Store0", ProfileName = "Store0", Timestamp = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc) }];
        }

        return batch;
    }

    private static List<Profile> Batch(int size, int stores) =>
    [
        .. Enumerable.Range(0, size).Select(i => new Profile
        {
            Id = $"5f00{i:x4}0000000000000000",
            StartDate = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(i).ToString("O"),
            DefaultProfile = "Store0",
            Store = Enumerable.Range(0, stores).ToDictionary(s => $"Store{s}", _ => new ProfileData
            {
                Basal = [new TimeValue { Time = "00:00", Value = 0.8 }],
                CarbRatio = [new TimeValue { Time = "00:00", Value = 10 }],
                Sens = [new TimeValue { Time = "00:00", Value = 50 }],
                TargetLow = [new TimeValue { Time = "00:00", Value = 90 }],
                TargetHigh = [new TimeValue { Time = "00:00", Value = 120 }],
            }),
        }),
    ];

    private async Task<int> CallsAsync(IReadOnlyList<Profile> profiles)
    {
        _doubles.Clear();
        await Decomposer().DecomposeBatchAsync(profiles, WriteOrigin.Live);
        return _doubles.Sum(d => d.Invocations.Count);
    }

    private static IProfileProjectionService NoDocumentIds(Mock<IProfileProjectionService> projection)
    {
        projection
            .Setup(p => p.ResolveDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        return projection.Object;
    }

    private Mock<T> Double<T>() where T : class
    {
        var mock = new Mock<T>();
        _doubles.Add(mock);
        return mock;
    }

    private Mock<TRepository> Table<TRepository, TRecord>()
        where TRepository : class, ILegacyKeyedRepository<TRecord>
        where TRecord : class, IV4Record
    {
        var mock = Double<TRepository>();
        mock.HoldingNothing<TRepository, TRecord>();
        mock.As<ILegacyKeyedRepository<TRecord>>()
            .Setup(r => r.BulkUpsertByLegacyIdAsync(
                It.IsAny<IReadOnlyList<TRecord>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<TRecord> records, WriteOrigin _, bool _, CancellationToken _) =>
                new LegacyUpsertBatch<TRecord>(
                    records.ToDictionary(r => r.LegacyId!, r => new LegacyUpsert<TRecord>(r, UpsertOutcome.Created)),
                    0));
        return mock;
    }

    private ProfileDecomposer Decomposer()
    {
        var therapy = _therapy = Table<ITherapySettingsRepository, TherapySettings>();
        therapy.Setup(r => r.GetDefaultsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        therapy.Setup(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                _stored.Where(document => ids.Contains(document.Key)).ToDictionary(document => document.Key, document => document.Value));
        therapy.Setup(r => r.GetUserDeletedDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<string>());
        therapy.Setup(r => r.GetDocumentRowsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        therapy.Setup(r => r.DeleteByLegacyIdPrefixAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        var registrations = new Mock<IRemoteControlRegistrationRepository>();
        registrations.Setup(r => r.GetServedEchoesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([new RemoteControlEcho("fields", [])]);
        return new ProfileDecomposer(
            therapy.Object,
            Table<IBasalScheduleRepository, BasalSchedule>().Object,
            Table<ICarbRatioScheduleRepository, CarbRatioSchedule>().Object,
            Table<ISensitivityScheduleRepository, SensitivitySchedule>().Object,
            Table<ITargetRangeScheduleRepository, TargetRangeSchedule>().Object,
            Double<ITempBasalRateReresolver>().Object,
            Double<ILoopClosedLoopStamper>().Object,
            _moves.Object,
            NoDocumentIds(Double<IProfileProjectionService>()),
            new AuditContext(),
            NullLogger<ProfileDecomposer>.Instance,
            registrations.Object,
            TimeProvider.System);
    }
}
