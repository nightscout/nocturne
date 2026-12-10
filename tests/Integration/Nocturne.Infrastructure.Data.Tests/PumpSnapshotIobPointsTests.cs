using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// <see cref="PumpSnapshotRepository.GetIobPointsAsync"/> against PostgreSQL as <c>nocturne_app</c>: its SQL
/// projection gives the points <see cref="PumpIobPoint.Of"/> gives of the same rows read back whole.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class PumpSnapshotIobPointsTests(RlsCompletenessFixture fx)
{
    private static readonly DateTime Start = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task GetIobPointsAsync_GivesThePointsOfTheSnapshotsReadBack()
    {
        var tenant = Guid.NewGuid();
        await using (var migrator = await fx.OpenMigratorConnectionAsync())
            await migrator.SeedTenantAsync(tenant, $"pip-{tenant:N}", "pump-iob-points");
        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        await using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql(conn).Options)
        {
            TenantId = tenant,
        };
        var status = Guid.NewGuid();
        context.PumpSnapshots.AddRange(
            new PumpSnapshotEntity { Id = Guid.CreateVersion7(), Timestamp = Start.AddMinutes(1), Iob = 1.5, BolusIob = 0.4, Device = "pump://a", CorrelationId = status },
            new PumpSnapshotEntity { Id = Guid.CreateVersion7(), Timestamp = Start.AddMinutes(2), BolusIob = 0.3 },
            new PumpSnapshotEntity { Id = Guid.CreateVersion7(), Timestamp = Start.AddMinutes(3), Iob = 0.0, Device = "pump://b" },
            new PumpSnapshotEntity { Id = Guid.CreateVersion7(), Timestamp = Start.AddMinutes(4), Iob = 2.0, DeletedAt = Start });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var repository = new PumpSnapshotRepository(
            new TestNocturneDbContextFactory(context), new SystemAuditContext(), NullLogger<PumpSnapshotRepository>.Instance);

        var points = await repository.GetIobPointsAsync(Start, Start.AddHours(1));
        var snapshots = await repository.GetAsync(Start, Start.AddHours(1), null, null, 100, 0, descending: false);

        points.Should().HaveCount(3);
        points.Should().Equal(snapshots.OrderBy(s => s.Timestamp).Select(PumpIobPoint.Of));
        points[0].Should().Be(new PumpIobPoint(Start.AddMinutes(1), 1.5, 0.4, "pump://a", status));
    }
}
