using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>A source's sensor readings that stop a late copy of them from being stored.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "SensorGlucose")]
public class SensorGlucoseRepositoryHeldTimesTests : IDisposable
{
    private const string Connector = "tidepool-connector";
    private static readonly DateTime Start = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _otherTenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public SensorGlucoseRepositoryHeldTimesTests() =>
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "site").SeedTenant(_otherTenant, "other");

    public void Dispose() => _db.Dispose();

    private async Task StoreAsync(DateTime at, string? source = Connector, Guid? tenant = null, bool? deletedByUser = null)
    {
        await using var db = _db.CreateContext(tenant ?? _tenant);
        var row = new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant ?? _tenant,
            LegacyId = Guid.NewGuid().ToString("N"),
            Timestamp = at,
            Mgdl = 120,
            DataSource = source,
            DeletedAt = deletedByUser is null ? null : at,
        };
        db.Add(row);
        db.Entry(row).Property("DeletedByUser").CurrentValue = deletedByUser ?? false;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task HeldTimes_AreThoseOfTheSourcesReadingsInTheWindow_AndOfThoseAPersonDeleted()
    {
        var end = Start.AddHours(1);
        await StoreAsync(Start);
        await StoreAsync(end);
        await StoreAsync(Start.AddMinutes(10), deletedByUser: true);
        await StoreAsync(Start.AddMinutes(20), deletedByUser: false);
        await StoreAsync(Start.AddMinutes(30), "dexcom-connector");
        await StoreAsync(Start.AddMinutes(35), source: null);
        await StoreAsync(Start.AddMinutes(40), tenant: _otherTenant);
        await StoreAsync(Start.AddMinutes(-1));
        await StoreAsync(end.AddMinutes(1));

        await using var context = _db.CreateContext(_tenant);
        var repository = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(context), Mock.Of<IDuplicateLinker>(), new TestAuditActor(),
            NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);

        (await repository.GetHeldTimesAsync(Connector, Start, end))
            .Should().BeEquivalentTo([Start, Start.AddMinutes(10), end]);
    }
}
