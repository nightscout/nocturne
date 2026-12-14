using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>AddOwnInsulinFlag</c> on a real PostgreSQL as the migrator, over two tenants holding insulins
/// picked as "custom" beside insulins that are not, then runs its SQL again.
/// </summary>
public class AddOwnInsulinFlagFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261213221303_MakeInsulinConcentrationNullable";
    private const string Migration = "20261214005556_AddOwnInsulinFlag";

    internal static readonly Guid First = Guid.Parse("c1111111-1111-7111-8111-111111115842");
    internal static readonly Guid Second = Guid.Parse("c2222222-2222-7222-8222-222222225842");

    private string _migrator = string.Empty;

    internal Dictionary<string, (bool Own, string? Formulation)> AfterUp { get; private set; } = [];
    internal Dictionary<string, (bool Own, string? Formulation)> AfterSecondRun { get; private set; } = [];
    internal HashSet<string> Touched { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "own_insulin_flag");
        _migrator = database.MigratorConnectionString;

        await NpgsqlTestCommands.SeedTenantAsync(_migrator, First);
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Second);

        await InsulinAsync(First, "custom-first", "'custom'");
        await InsulinAsync(Second, "custom-second", "'custom'");
        await InsulinAsync(First, "custom-deleted", "'custom'", deleted: true);
        await InsulinAsync(First, "catalogue", "'humalog'");
        await InsulinAsync(Second, "catalogue-second", "'fiasp'");
        await InsulinAsync(First, "none", "NULL");

        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator)))
            await context.GetService<IMigrator>().MigrateAsync(Migration);
        AfterUp = await InsulinsAsync();
        Touched = await TouchedAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, AddOwnInsulinFlag.MoveCustomInsulinsToTheFlagSql);
        AfterSecondRun = await InsulinsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task InsulinAsync(Guid tenant, string name, string formulation, bool deleted = false) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO patient_insulins
                (id, tenant_id, name, role, insulin_category, formulation_id, dia, peak, curve,
                 is_current, is_primary, deleted_at, sys_created_at, sys_updated_at)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{name}', 'Bolus', 'RapidActing', {formulation}, 4.0, 75, 'rapid-acting',
                    true, false, {(deleted ? "now()" : "NULL")}, '2026-01-01Z', '2026-01-01Z');
            """);

    private async Task<HashSet<string>> TouchedAsync()
    {
        var names = new HashSet<string>();
        foreach (var tenant in new[] { First, Second })
        {
            await using var conn = new NpgsqlConnection(_migrator);
            await conn.OpenAsync();
            await conn.PinTenantAsync(tenant);
            foreach (var name in await conn.QueryAsync(
                "SELECT name FROM patient_insulins WHERE sys_updated_at > sys_created_at",
                r => r.GetString(0)))
                names.Add(name);
        }
        return names;
    }

    private async Task<Dictionary<string, (bool Own, string? Formulation)>> InsulinsAsync()
    {
        var rows = new Dictionary<string, (bool, string?)>();
        foreach (var tenant in new[] { First, Second })
        {
            await using var conn = new NpgsqlConnection(_migrator);
            await conn.OpenAsync();
            await conn.PinTenantAsync(tenant);
            foreach (var row in await conn.QueryAsync(
                "SELECT name, is_own_insulin, formulation_id FROM patient_insulins",
                r => (r.GetString(0), r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetString(2))))
                rows[row.Item1] = (row.Item2, row.Item3);
        }
        return rows;
    }
}

[Trait("Category", "Integration")]
public class AddOwnInsulinFlagTests(AddOwnInsulinFlagFixture fixture) : IClassFixture<AddOwnInsulinFlagFixture>
{
    [Theory]
    [InlineData("custom-first")]
    [InlineData("custom-second")]
    [InlineData("custom-deleted")]
    public void An_insulin_picked_as_custom_in_any_tenant_gets_the_flag_and_no_formulation(string name) =>
        fixture.AfterUp[name].Should().Be((true, (string?)null));

    [Theory]
    [InlineData("catalogue", "humalog")]
    [InlineData("catalogue-second", "fiasp")]
    [InlineData("none", null)]
    public void Any_other_insulin_is_untouched(string name, string? formulation) =>
        fixture.AfterUp[name].Should().Be((false, formulation));

    [Fact]
    public void Only_the_rows_it_moves_take_a_new_modified_time() =>
        fixture.Touched.Should().BeEquivalentTo(["custom-first", "custom-second", "custom-deleted"]);

    [Fact]
    public void No_stored_row_holds_custom() =>
        fixture.AfterUp.Values.Should().NotContain(r => r.Formulation == "custom");

    [Fact]
    public void Running_it_again_changes_nothing() =>
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);
}
