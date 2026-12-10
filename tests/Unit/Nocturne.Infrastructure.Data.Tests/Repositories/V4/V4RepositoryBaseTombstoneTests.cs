using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// The tombstones a wire id names in one record table: its deleted rows under the id, the legacy id or
/// the sync identifier, each with its correlation and who deleted it, and never a live row.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class V4RepositoryBaseTombstoneTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000005");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly BGCheckRepository _bgChecks;

    public V4RepositoryBaseTombstoneTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _bgChecks = new BGCheckRepository(
            new TestNocturneDbContextFactory(_context), new Mock<IDuplicateLinker>().Object,
            new Mock<IAuditContext>().Object, NullLogger<BGCheckRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private BGCheckEntity Seed(string legacyId, bool? deletedByUser, string? syncIdentifier = null)
    {
        var entity = new BGCheckEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyId,
            DataSource = "meter",
            SyncIdentifier = syncIdentifier,
            CorrelationId = Guid.CreateVersion7(),
            Timestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            Glucose = 100,
            DeletedAt = deletedByUser is null ? null : DateTime.UtcNow,
        };
        _context.BGChecks.Add(entity);
        _context.Entry(entity).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = deletedByUser ?? false;
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
        return entity;
    }

    private string Table => _context.Model.FindEntityType(typeof(BGCheckEntity))!.GetTableName()!;

    [Fact]
    public async Task ARowTheUserDeleted_IsATombstoneUnderItsLegacyId()
    {
        var deleted = Seed("bg-1", deletedByUser: true);

        (await _bgChecks.GetTombstonesAsync("bg-1")).Should().Equal(
            new StoredTombstone(Table, deleted.Id, deleted.CorrelationId, DeletedByUser: true));
    }

    [Fact]
    public async Task ARowTheSystemDeleted_IsATombstoneNotDeletedByTheUser()
    {
        var deleted = Seed("bg-1", deletedByUser: false);

        (await _bgChecks.GetTombstonesAsync("bg-1")).Should().Equal(
            new StoredTombstone(Table, deleted.Id, deleted.CorrelationId, DeletedByUser: false));
    }

    [Fact]
    public async Task ALiveRow_IsNoTombstone()
    {
        Seed("bg-1", deletedByUser: null);

        (await _bgChecks.GetTombstonesAsync("bg-1")).Should().BeEmpty();
    }

    [Fact]
    public async Task ADeletedRow_IsFoundUnderItsId()
    {
        var deleted = Seed("bg-1", deletedByUser: true);
        Seed("bg-2", deletedByUser: true);

        (await _bgChecks.GetTombstonesAsync(deleted.Id.ToString())).Select(t => t.Id).Should().Equal(deleted.Id);
    }

    [Fact]
    public async Task ADeletedRow_IsFoundUnderItsSyncIdentifier()
    {
        var deleted = Seed("bg-1", deletedByUser: true, syncIdentifier: "meter-reading-7");

        (await _bgChecks.GetTombstonesAsync("meter-reading-7")).Select(t => t.Id).Should().Equal(deleted.Id);
    }
}
