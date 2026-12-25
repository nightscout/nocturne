using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A span whose row was erased leaves only a block under its legacy id: an upsert of that id writes
/// nothing and is answered as skipped, as one a user tombstone governs is, and
/// <see cref="StateSpanLegacyKeys"/> reads the id as held by a user delete.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class StateSpanRepositoryBlockTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly StateSpanRepository _spans;

    public StateSpanRepositoryBlockTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _spans = new StateSpanRepository(
            new TestNocturneDbContextFactory(_context), new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(), NullLogger<StateSpanRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task BlockAsync(string table, string key)
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantId,
            RecordTable = table,
            KeyKind = RecreationBlockKind.LegacyId,
            Key = key,
            DeletedAt = DateTime.UtcNow,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private static StateSpan Override(string originalId) => new()
    {
        Category = StateSpanCategory.Override,
        State = "Active",
        StartTimestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
        OriginalId = originalId,
        Source = "loop",
    };

    [Fact]
    public async Task GetTakenKeysAsync_NamesAKeyWhoseDeletedSpanWasErased()
    {
        await BlockAsync(_context.Model.FindEntityType(typeof(StateSpanEntity))!.GetTableName()!, "override-erased");
        await _spans.BulkUpsertAsync([Override("override-live")], WriteOrigin.Live);

        var taken = await _spans.GetTakenKeysAsync(["override-erased", "override-live", "override-free"]);

        taken.Should().BeEquivalentTo("override-erased", "override-live");
    }

    [Fact]
    public async Task BulkUpsertAsync_ABlockedLegacyId_WritesNothingAndIsSkipped()
    {
        await BlockAsync(_context.Model.FindEntityType(typeof(StateSpanEntity))!.GetTableName()!, "override-erased");

        var written = await _spans.BulkUpsertAsync([Override("override-erased"), Override("override-free")], WriteOrigin.Live);

        written.Select(w => (w.Span.OriginalId, w.Outcome)).Should().Equal(
            ("override-erased", (UpsertOutcome?)null),
            ("override-free", UpsertOutcome.Created));
        _context.StateSpans.IncludingDeleted().Select(s => s.LegacyId).Should().Equal("override-free");
    }

    [Fact]
    public async Task TheIdOfAnErasedSpan_IsHeldAsUserDeleted_SoAPulledCopyIsNotTakenForNew()
    {
        await BlockAsync(_context.Model.FindEntityType(typeof(StateSpanEntity))!.GetTableName()!, "override-erased");
        var keys = new StateSpanLegacyKeys(new TestNocturneDbContextFactory(_context), [nameof(StateSpanCategory.Override)]);

        var held = await keys.GetHeldLegacyIdsAsync(["override-erased", "override-free"], CancellationToken.None);

        held.Held.Should().Equal("override-erased");
        held.DeletedByUser.Should().Equal("override-erased");
    }

    [Fact]
    public async Task ThePumpSuspensionOfAStatusThatWasErased_IsReadAsDeleted()
    {
        var (erased, free) = (PumpSuspensionSpanKeys.OfStatus(Guid.CreateVersion7()), PumpSuspensionSpanKeys.OfStatus(Guid.CreateVersion7()));
        await BlockAsync(_context.Model.FindEntityType(typeof(StateSpanEntity))!.GetTableName()!, erased);

        (await _spans.GetDeletedPumpSuspensionsAsync([erased, free])).Should().Equal(erased);
    }

    [Fact]
    public async Task BulkUpsertAsync_ABlockOfAnotherTable_WritesTheSpan()
    {
        await BlockAsync("notes", "override-free");

        var written = await _spans.BulkUpsertAsync([Override("override-free")], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Outcome.Should().Be(UpsertOutcome.Created);
    }
}
