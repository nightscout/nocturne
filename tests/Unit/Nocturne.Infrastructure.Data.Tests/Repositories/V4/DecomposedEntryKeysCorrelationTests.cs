using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A v3 history page reads which entry types hold its deleted rows' correlation ids live, to find the rows an
/// edit that changed the type moved, before it resolves any served id.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class DecomposedEntryKeysCorrelationTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000c7");
    private static readonly DateTime At = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Each_correlation_id_is_named_with_the_types_whose_live_readings_hold_it()
    {
        Guid both = Guid.CreateVersion7(), meter = Guid.CreateVersion7(), deleted = Guid.CreateVersion7(), unasked = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.AddRange(
                new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 120, CorrelationId = both },
                new CalibrationEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, CorrelationId = both },
                new MeterGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 90, CorrelationId = meter },
                new MeterGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 90, CorrelationId = deleted, DeletedAt = At },
                new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 120, CorrelationId = unasked },
                new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 120 });
            await db.SaveChangesAsync();
        }
        var keys = new DecomposedEntryKeys(new TestNocturneDbContextFactory(_db.CreateContext()), TimeProvider.System);

        var held = await keys.GetLiveTypesByCorrelationIdAsync([both, meter, deleted]);

        held.Keys.Should().BeEquivalentTo([both, meter]);
        held[both].Should().BeEquivalentTo("sgv", "cal");
        held[meter].Should().BeEquivalentTo("mbg");
        (await keys.GetLiveTypesByCorrelationIdAsync([])).Should().BeEmpty();
    }
}
