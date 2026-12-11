using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A health-series row whose purge left a block under its id is not written again by a writer that
/// derives the key from its own record id, as a user tombstone on that id holds it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class HealthSeriesRepositoryBlockTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000000d");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly BodyWeightRepository _weights;

    public HealthSeriesRepositoryBlockTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _weights = new BodyWeightRepository(new TestNocturneDbContextFactory(_context), TimeProvider.System);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task BlockAsync(string table, Guid id)
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantId,
            RecordTable = table,
            KeyKind = RecreationBlockKind.Id,
            Key = id.ToString(),
            DeletedAt = DateTime.UtcNow,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private static BodyWeight Weight(Guid id) =>
        new() { Id = id.ToString(), Mills = 1_772_000_000_000, WeightKg = 80m };

    [Fact]
    public async Task ABlockedId_IsNotWrittenAgain()
    {
        var blocked = Guid.CreateVersion7();
        var free = Guid.CreateVersion7();
        await BlockAsync(_context.Model.FindEntityType(typeof(BodyWeightEntity))!.GetTableName()!, blocked);

        await _weights.UpsertAsync([Weight(blocked), Weight(free)]);

        _context.BodyWeights.IncludingDeleted().Select(w => w.Id).Should().Equal(free);
    }

    [Fact]
    public async Task ABlockOfAnotherTable_HoldsNothing()
    {
        var id = Guid.CreateVersion7();
        await BlockAsync("notes", id);

        await _weights.UpsertAsync([Weight(id)]);

        _context.BodyWeights.Select(w => w.Id).Should().Equal(id);
    }
}
