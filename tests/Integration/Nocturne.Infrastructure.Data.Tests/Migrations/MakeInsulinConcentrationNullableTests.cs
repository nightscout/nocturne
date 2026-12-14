using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>MakeInsulinConcentrationNullable</c> on a real PostgreSQL as the migrator, over insulins
/// stored with a concentration.
/// </summary>
public class MakeInsulinConcentrationNullableFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261212181028_AddConnectorLastErrorReason";
    private const string Migration = "20261213221303_MakeInsulinConcentrationNullable";

    internal static readonly Guid Tenant = Guid.Parse("c1111111-1111-7111-8111-111111115106");

    private string _migrator = string.Empty;

    internal Dictionary<string, int?> Before { get; private set; } = [];
    internal Dictionary<string, int?> AfterUp { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "insulin_concentration_nullable");
        _migrator = database.MigratorConnectionString;
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Tenant);

        await InsulinAsync("u100", 100);
        await InsulinAsync("u200", 200);

        Before = await ConcentrationsAsync();
        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator)))
            await context.GetService<IMigrator>().MigrateAsync(Migration);

        await InsulinAsync("none", null);
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, Tenant, $"""
            INSERT INTO patient_insulins
                (id, tenant_id, name, role, insulin_category, dia, peak, curve,
                 is_current, is_primary, sys_created_at, sys_updated_at)
            VALUES ('{Guid.CreateVersion7()}', '{Tenant}', 'omitted', 'Bolus', 'RapidActing', 4.0, 75, 'rapid-acting',
                    true, false, now(), now());
            """);
        AfterUp = await ConcentrationsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task InsulinAsync(string name, int? concentration) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, Tenant, $"""
            INSERT INTO patient_insulins
                (id, tenant_id, name, role, insulin_category, dia, peak, curve, concentration,
                 is_current, is_primary, sys_created_at, sys_updated_at)
            VALUES ('{Guid.CreateVersion7()}', '{Tenant}', '{name}', 'Bolus', 'RapidActing', 4.0, 75, 'rapid-acting',
                    {(concentration is { } c ? c.ToString() : "NULL")}, true, false, now(), now());
            """);

    private async Task<Dictionary<string, int?>> ConcentrationsAsync()
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        await conn.PinTenantAsync(Tenant);
        var rows = await conn.QueryAsync(
            "SELECT name, concentration FROM patient_insulins",
            r => (r.GetString(0), r.IsDBNull(1) ? (int?)null : r.GetInt32(1)));
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }
}

[Trait("Category", "Integration")]
public class MakeInsulinConcentrationNullableTests(MakeInsulinConcentrationNullableFixture fixture)
    : IClassFixture<MakeInsulinConcentrationNullableFixture>
{
    [Fact]
    public void Up_keeps_every_stored_concentration() =>
        fixture.AfterUp.Where(r => r.Key is not ("none" or "omitted")).Should().BeEquivalentTo(fixture.Before);

    [Fact]
    public void An_insert_that_leaves_out_the_column_stores_none() =>
        fixture.AfterUp.Should().Contain("omitted", (int?)null);

    [Fact]
    public void The_column_takes_an_insulin_with_no_concentration() =>
        fixture.AfterUp.Should().Contain("none", (int?)null);
}
