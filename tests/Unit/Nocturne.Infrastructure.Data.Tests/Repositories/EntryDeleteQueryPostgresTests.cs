using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Integration")]
public class EntryDeleteQueryPostgresTests(EntryDeleteQueryPostgresTests.Database database)
    : IClassFixture<EntryDeleteQueryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("entry_delete_query");

    [Fact]
    public async Task TrioDelete_UsesIndexesForBothTheClientIdAndTheTimestamp()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var id = Guid.NewGuid().ToString();
        for (var i = 0; i < 3000; i++)
        {
            var clientId = i == 1 ? id : Guid.NewGuid().ToString();
            var at = i == 2 ? start.AddMilliseconds(1) : start.AddMinutes(i);
            db.SensorGlucose.Add(new SensorGlucoseEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = at, Mgdl = 100,
                AdditionalPropertiesJson = $$"""{"clientId":"{{clientId}}"}""",
            });
        }
        await db.SaveChangesAsync();
        // SaveChanges cuts record times to milliseconds. Seed the last PostgreSQL microsecond directly.
        var last = start.AddMicroseconds(999);
        await db.SensorGlucose.Where(e => e.Timestamp == start)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Timestamp, last));
        await using var migrator = new NpgsqlConnection(database.MigratorConnectionString);
        await migrator.OpenAsync();
        await using var analyze = new NpgsqlCommand("ANALYZE sensor_glucose", migrator);
        await analyze.ExecuteNonQueryAsync();

        var matches = db.SensorGlucose.MatchingEntry(id, start);
        (await matches.Select(e => e.Timestamp).ToListAsync())
            .Should().BeEquivalentTo([last, start.AddMinutes(1)]);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var candidates = matches.Select(e => new { e.Id, Type = "sgv" })
            .Concat(db.MeterGlucose.MatchingEntry(id, start).Select(e => new { e.Id, Type = "mbg" }))
            .Concat(db.Calibrations.MatchingEntry(id, start).Select(e => new { e.Id, Type = "cal" }))
            .Take(2);
        await using var explain = candidates.CreateDbCommand();
        explain.CommandText = "EXPLAIN (FORMAT JSON) " + explain.CommandText;
        var plan = (string)(await explain.ExecuteScalarAsync())!;
        plan.Should().Contain("BitmapOr").And.Contain("ix_sensor_glucose_tenant_client_id");
    }
}
