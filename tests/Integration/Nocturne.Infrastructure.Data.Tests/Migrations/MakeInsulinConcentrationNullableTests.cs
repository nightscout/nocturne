using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>MakeInsulinConcentrationNullable</c> on a real PostgreSQL as the migrator, over two tenants
/// holding insulins stored with the formulation "custom" beside insulins of other formulations, then
/// runs its SQL again.
/// </summary>
public class MakeInsulinConcentrationNullableFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261212181028_AddConnectorLastErrorReason";
    private const string Migration = "20261213184744_MakeInsulinConcentrationNullable";

    internal static readonly Guid First = Guid.Parse("c1111111-1111-7111-8111-111111115106");
    internal static readonly Guid Second = Guid.Parse("c2222222-2222-7222-8222-222222225106");

    private string _migrator = string.Empty;

    internal Dictionary<string, InsulinFormulationRow> Before { get; private set; } = [];
    internal Dictionary<string, InsulinFormulationRow> AfterUp { get; private set; } = [];
    internal Dictionary<string, InsulinFormulationRow> AfterSecondRun { get; private set; } = [];
    internal bool AnInsulinWithNoConcentrationWasStored { get; private set; }

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "insulin_concentration_nullable");
        _migrator = database.MigratorConnectionString;

        await NpgsqlTestCommands.SeedTenantAsync(_migrator, First);
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Second);

        await InsulinAsync(First, "custom", "'custom'", 100);
        await InsulinAsync(First, "custom-u200", "'custom'", 200);
        await InsulinAsync(Second, "second-tenant", "'custom'", 100);
        await InsulinAsync(First, "humalog", "'humalog'", 100);
        await InsulinAsync(First, "humalog-u200", "'humalog-u200'", 200);
        await InsulinAsync(Second, "none", "NULL", 100);
        await InsulinAsync(Second, "customised", "'customised'", 100);

        Before = await InsulinsAsync();
        await MigrateToAsync(Migration);
        AfterUp = await InsulinsAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, MakeInsulinConcentrationNullable.ClearCustomFormulationSql);
        AfterSecondRun = await InsulinsAsync();

        await InsulinAsync(First, "no-concentration", "NULL", null);
        AnInsulinWithNoConcentrationWasStored = (await InsulinsAsync()).ContainsKey("no-concentration");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task InsulinAsync(Guid tenant, string name, string formulationId, int? concentration) =>
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO patient_insulins
                (id, tenant_id, name, role, insulin_category, dia, peak, curve, concentration, formulation_id,
                 is_current, is_primary, sys_created_at, sys_updated_at)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{name}', 'Bolus', 'RapidActing', 4.0, 75, 'rapid-acting',
                    {(concentration is { } c ? c.ToString() : "NULL")}, {formulationId}, true, false, now(), now());
            """);

    private async Task<Dictionary<string, InsulinFormulationRow>> InsulinsAsync()
    {
        var rows = new Dictionary<string, InsulinFormulationRow>();
        foreach (var tenant in new[] { First, Second })
        {
            await using var conn = new NpgsqlConnection(_migrator);
            await conn.OpenAsync();
            await conn.PinTenantAsync(tenant);
            foreach (var row in await conn.QueryAsync(
                         "SELECT name, formulation_id, concentration FROM patient_insulins",
                         r => new InsulinFormulationRow(
                             r.GetString(0),
                             r.IsDBNull(1) ? null : r.GetString(1),
                             r.IsDBNull(2) ? null : r.GetInt32(2))))
                rows[row.Name] = row;
        }

        return rows;
    }

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

internal sealed record InsulinFormulationRow(string Name, string? FormulationId, int? Concentration);

[Trait("Category", "Integration")]
public class MakeInsulinConcentrationNullableTests(MakeInsulinConcentrationNullableFixture fixture)
    : IClassFixture<MakeInsulinConcentrationNullableFixture>
{
    [Theory]
    [InlineData("custom")]
    [InlineData("custom-u200")]
    [InlineData("second-tenant")]
    public void Up_gives_an_insulin_stored_as_custom_no_formulation_in_each_tenant_and_keeps_its_concentration(string name)
    {
        fixture.Before[name].FormulationId.Should().Be("custom");
        fixture.AfterUp[name].Should().Be(fixture.Before[name] with { FormulationId = null });
    }

    [Theory]
    [InlineData("humalog")]
    [InlineData("humalog-u200")]
    [InlineData("none")]
    [InlineData("customised")]
    public void Up_leaves_every_other_insulin_as_it_was(string name) =>
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);

    [Fact]
    public void Running_it_again_changes_nothing() =>
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);

    [Fact]
    public void The_column_takes_an_insulin_with_no_concentration() =>
        fixture.AnInsulinWithNoConcentrationWasStored.Should().BeTrue();
}
