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
}
