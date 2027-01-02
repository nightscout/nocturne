// Target project: tests/Integration/Nocturne.Infrastructure.Data.Tests
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Infrastructure.Data.Tests;

[Trait("Category", "Integration")]
public class Tenancy_LegacyIdCaseLeavesAddedCarbs(Tenancy_LegacyIdCaseLeavesAddedCarbs.Database database)
    : IClassFixture<Tenancy_LegacyIdCaseLeavesAddedCarbs.Database>
{
    public sealed class Database() : MigratedDatabase("legacy_id_case_added_carbs");

    private static readonly DateTime Day = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly string Uuid = "abcdef12-93b2-4f6e-8a57-1c2d3e4fabcd";

    private readonly ListLogger<LegacyIdCaseBackfill> _log = new();

    /// <summary>A person added carbs, which have no legacy id, to the group of the later upload.</summary>
    [Fact]
    public async Task Carbs_a_person_added_to_a_dose_stay_in_its_meal()
    {
        var tenant = await TenantAsync();
        var (first, second) = (new Guid("11111111-0000-0000-0000-000000000000"), new Guid("22222222-0000-0000-0000-000000000000"));
        var (older, later, added) = (Bolus(tenant, 2), Bolus(tenant, 2), Carbs(tenant, 30));
        (older.CorrelationId, later.CorrelationId, added.CorrelationId, added.DataSource) = (first, second, second, "manual");
        await StoreAsync(tenant, (older, later), (20, 1), added);

        await RunAsync(tenant);

        await using var db = Context(tenant);
        var (bolus, carbs) = (await db.Boluses.AsNoTracking().SingleAsync(), await db.CarbIntakes.AsNoTracking().SingleAsync());
        bolus.Id.Should().Be(later.Id);
        bolus.CorrelationId.Should().Be(carbs.CorrelationId);
    }

    private static BolusEntity Bolus(Guid tenant, double insulin) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = Day, Insulin = insulin, DataSource = "source" };

    private static CarbIntakeEntity Carbs(Guid tenant, double carbs) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = Day, Carbs = carbs, DataSource = "source" };

    /// <summary>
    /// Stores <paramref name="pair"/> under one uuid, the first in lower case and the second in upper case, each written that
    /// many hours ago. An entity is saved with its id in lower case, so the column is written after it.
    /// </summary>
    private async Task StoreAsync<T>(Guid tenant, (T Lower, T Upper) pair, (int Lower, int Upper) hoursAgo, params object[] others)
        where T : class, ILegacyIdentified
    {
        await using (var db = Context(tenant))
        {
            db.AddRange([.. others, pair.Lower, pair.Upper]);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var entity = db.Model.FindEntityType(typeof(T))!;
            var column = entity.FindProperty(nameof(ILegacyIdentified.LegacyId))!.GetColumnName();
            foreach (var (id, key, hours) in new[] { (pair.Lower.Id, Uuid, hoursAgo.Lower), (pair.Upper.Id, Uuid.ToUpperInvariant(), hoursAgo.Upper) })
            {
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE " + entity.GetTableName() + " SET " + column + " = {1}, sys_updated_at = now() - make_interval(hours => {2}) WHERE id = {0}",
                    id, key, hours);
            }
        }
    }

    private async Task RunAsync(Guid tenant, params IInterceptor[] interceptors)
    {
        await using var db = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>(TestContexts.Options(database.AppConnectionString)).AddInterceptors(interceptors).Options)
        {
            TenantId = tenant,
        };
        var backfill = new LegacyIdCaseBackfill(db.AsFactory(), 5_000, _log);
        for (TableWalkPosition? position = TableWalkPosition.Start; position is not null;)
            position = (await backfill.RunAsync(LegacyIdCaseScope.Records, position)).Next;
    }

    private async Task<Guid> TenantAsync()
    {
        var tenant = Guid.CreateVersion7();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"c{tenant:N}", "copies");
        return tenant;
    }

    private NocturneDbContext Context(Guid tenant) =>
        new(TestContexts.Options(database.AppConnectionString)) { TenantId = tenant };
}

