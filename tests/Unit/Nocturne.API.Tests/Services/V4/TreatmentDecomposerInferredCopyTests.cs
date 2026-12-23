using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A person's careportal "Insulin Change" that Nocturne also inferred from the reservoir level: deleting
/// the treatment from a V1 or V3 client, or editing it into another kind, brings the inferred copy back
/// and replays it, after the delete's own reaction, as a V4 delete of the entry does.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerInferredCopyTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime InferredAt = new(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc);
    private const string LegacyId = "6500000000000000000000c1";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly NocturneDbContext _dedupContext;
    private readonly List<(string Reaction, Guid Id)> _reactions = [];
    private readonly TreatmentDecomposer _decomposer;
    private readonly DeviceEventRepository _events;

    public TreatmentDecomposerInferredCopyTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _dedupContext = _db.CreateContext();
        var factory = _context.AsFactory();
        var linker = DeduplicationModules.Linker(_dedupContext.AsFactory());
        var reactor = new Mock<IDeviceEventReactor>();
        reactor
            .Setup(r => r.OnDeletedAsync(It.IsAny<IReadOnlyList<V4Models.DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<V4Models.DeviceEvent> events, CancellationToken _) => _reactions.AddRange(events.Select(e => ("deleted", e.Id))))
            .Returns(Task.CompletedTask);
        reactor
            .Setup(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<V4Models.DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<V4Models.DeviceEvent> events, CancellationToken _) => _reactions.AddRange(events.Select(e => ("replayed", e.Id))))
            .Returns(Task.CompletedTask);

        _decomposer = TreatmentDecomposerDoubles.Stored(factory, linker, new AuditContext(), deviceEventReactor: reactor.Object);
        _events = new DeviceEventRepository(factory, linker, new AuditContext(), NullLogger<DeviceEventRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _dedupContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private Task<V4Models.DeviceEvent> InferredAsync() =>
        _events.CreateAsync(
            new V4Models.DeviceEvent
            {
                Timestamp = InferredAt,
                EventType = DeviceEventType.ReservoirChange,
                DataSource = DataSources.CareLinkConnector,
                SyncIdentifier = "carelink_reservoir_change",
                IsInferred = true,
                LatestPossibleMills = InferredAt.AddMinutes(40).ToMills(),
            },
            WriteOrigin.Backfill);

    private async Task<Guid> InsulinChangeEntryAsync()
    {
        await _decomposer.DecomposeBatchAsync(
            [
                new Treatment
                {
                    Id = LegacyId,
                    EventType = "Insulin Change",
                    Mills = InferredAt.AddMinutes(20).ToMills(),
                    EnteredBy = "careportal",
                },
            ],
            WriteOrigin.Live);
        return await _context.DeviceEvents.AsNoTracking().Where(e => e.LegacyId == LegacyId).Select(e => e.Id).SingleAsync();
    }

    private async Task<IReadOnlyList<Guid>> LiveAsync() =>
        await _context.DeviceEvents.AsNoTracking().Where(e => !e.IsDuplicate).Select(e => e.Id).ToListAsync();

    [Fact]
    public async Task DeletingTheTreatment_BringsBackTheInferredCopy_AndReplaysItAfterTheDelete()
    {
        var inferred = await InferredAsync();
        var entry = await InsulinChangeEntryAsync();
        (await LiveAsync()).Should().Equal(entry);

        await _decomposer.DeleteByLegacyIdAsync(LegacyId, WriteOrigin.Live);

        (await LiveAsync()).Should().Equal(inferred.Id);
        _reactions.Should().Equal(("deleted", entry), ("replayed", inferred.Id));
    }

    [Fact]
    public async Task EditingTheTreatmentIntoANote_BringsBackTheInferredCopy_AndReplaysIt()
    {
        var inferred = await InferredAsync();
        var entry = await InsulinChangeEntryAsync();

        await _decomposer.DecomposeBatchAsync(
            [
                new Treatment
                {
                    Id = LegacyId,
                    EventType = "Note",
                    Notes = "not a change after all",
                    Mills = InferredAt.AddMinutes(20).ToMills(),
                    EnteredBy = "careportal",
                },
            ],
            WriteOrigin.Live);

        (await LiveAsync()).Should().Equal(inferred.Id);
        _reactions.Should().Equal(("deleted", entry), ("replayed", inferred.Id));
    }

    /// <summary>
    /// One upload that turns two entries into notes: the change Nocturne only inferred beside the entry still
    /// happened, and the one another source recorded is gone with every copy.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditingTwoTreatmentsIntoNotesAtOnce_DecidesEachChangeByItsOwnCopies(bool recordedFirst)
    {
        const string otherLegacyId = "6500000000000000000000c2";
        var inferredDay = recordedFirst ? 1 : 0;
        var recordedDay = 1 - inferredDay;
        V4Models.DeviceEvent Copy(int day, string source, bool inferred) => new()
        {
            Timestamp = InferredAt.AddDays(day),
            EventType = DeviceEventType.ReservoirChange,
            DataSource = source,
            SyncIdentifier = $"{source}-{day}",
            IsInferred = inferred,
            LatestPossibleMills = inferred ? InferredAt.AddDays(day).AddMinutes(40).ToMills() : null,
        };
        Treatment Upload(string id, int day, string eventType) => new()
        {
            Id = id,
            EventType = eventType,
            Notes = eventType == "Note" ? "not a change after all" : null,
            Mills = InferredAt.AddDays(day).AddMinutes(20).ToMills(),
            EnteredBy = "careportal",
        };
        var kept = await _events.CreateAsync(Copy(inferredDay, DataSources.CareLinkConnector, inferred: true), WriteOrigin.Backfill);
        await _events.CreateAsync(Copy(recordedDay, DataSources.CareLinkConnector, inferred: true), WriteOrigin.Backfill);
        await _events.CreateAsync(Copy(recordedDay, DataSources.GlookoConnector, inferred: false), WriteOrigin.Backfill);
        await _decomposer.DecomposeBatchAsync(
            [Upload(LegacyId, 0, "Insulin Change"), Upload(otherLegacyId, 1, "Insulin Change")], WriteOrigin.Live);
        _reactions.Clear();

        await _decomposer.DecomposeBatchAsync([Upload(LegacyId, 0, "Note"), Upload(otherLegacyId, 1, "Note")], WriteOrigin.Live);

        (await _context.DeviceEvents.AsNoTracking().Select(e => e.Id).ToListAsync()).Should().Equal(kept.Id);
        _reactions.Where(r => r.Reaction == "replayed").Should().Equal(("replayed", kept.Id));
    }
}
