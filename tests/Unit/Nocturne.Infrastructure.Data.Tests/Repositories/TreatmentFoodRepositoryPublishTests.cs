using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
public class TreatmentFoodRepositoryPublishTests : IDisposable
{
    private static readonly DateTime At = new(2026, 7, 20, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test");
    private readonly NocturneDbContext _context;
    private readonly RecordingRecordChanges _changes = new();

    public TreatmentFoodRepositoryPublishTests() => _context = _db.CreateContext();

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ACommittedCreate_PublishesTheBreakdownTypeOnce()
    {
        var carbIntake = Guid.CreateVersion7();
        _context.CarbIntakes.Add(new CarbIntakeEntity { Id = carbIntake, TenantId = TenantId, Timestamp = At, Carbs = 40 });
        await _context.SaveChangesAsync();
        var repository = new TreatmentFoodRepository(_context.AsFactory(), _changes);

        await repository.CreateAsync(new TreatmentFood { CarbIntakeId = carbIntake, Portions = 1, Carbs = 10 });

        _changes.Changes.Select(change => change.RecordType).Should().Equal(typeof(TreatmentFood));
    }
}
