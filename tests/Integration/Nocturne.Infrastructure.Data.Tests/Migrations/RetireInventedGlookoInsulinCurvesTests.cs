using System.Globalization;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>RetireInventedGlookoInsulinCurves</c> on a real PostgreSQL as the migrator, over two tenants
/// holding insulins shaped as the connector auto-created them with an invented curve, beside insulins
/// that each miss one part of the marker; then runs its SQL again, and takes it down.
/// </summary>
public class RetireInventedGlookoInsulinCurvesFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261203004118_MoveNocturneSettingsOutOfV3Settings";
    private const string Migration = "20261203072317_RetireInventedGlookoInsulinCurves";

    internal static readonly Guid First = Guid.Parse("c1111111-1111-7111-8111-111111114972");
    internal static readonly Guid Second = Guid.Parse("c2222222-2222-7222-8222-222222224972");

    internal static readonly string[] Repaired = ["bolus", "basal", "primary-bolus", "second-tenant", "audited-as-another-entity"];

    private static readonly DateTime Created = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);

    private string _migrator = string.Empty;

    internal Dictionary<string, InsulinRow> Before { get; private set; } = [];
    internal Dictionary<string, InsulinRow> AfterUp { get; private set; } = [];
    internal Dictionary<string, InsulinRow> AfterSecondRun { get; private set; } = [];
    internal Dictionary<string, InsulinRow> AfterDown { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "retire_invented_insulin_curves");
        _migrator = database.MigratorConnectionString;

        await NpgsqlTestCommands.SeedTenantAsync(_migrator, First);
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Second);

        await InsulinAsync(First, "bolus", Bolus, record: Record.Bolus(TimeSpan.FromSeconds(2)));
        await InsulinAsync(First, "basal", Basal, record: Record.Basal(TimeSpan.FromMinutes(1)));
        await InsulinAsync(First, "primary-bolus", Bolus, primary: true, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(Second, "second-tenant", Bolus, primary: true, record: Record.Bolus(TimeSpan.FromSeconds(5)));
        await InsulinAsync(First, "audited-as-another-entity", Bolus, auditedAs: "Bolus", record: Record.Bolus(TimeSpan.Zero));

        await InsulinAsync(First, "formulation", Bolus with { FormulationId = "'humalog'" }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "edited", Bolus, updatedAfter: TimeSpan.FromDays(1), record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "made-primary", Bolus, primary: true, updatedAfter: TimeSpan.FromMilliseconds(4), record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "audited", Bolus, auditedAs: "PatientInsulin", record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "no-record", Bolus);
        await InsulinAsync(First, "late-record", Bolus, record: Record.Bolus(TimeSpan.FromHours(1)));
        await InsulinAsync(First, "early-record", Bolus, record: Record.Bolus(TimeSpan.FromSeconds(-1)));
        await InsulinAsync(First, "basal-named-by-a-bolus", Basal, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "own-dia", Bolus with { Dia = 4.5 }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "own-peak", Bolus with { Peak = 65 }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "own-curve", Bolus with { Curve = "ultra-rapid" }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "u200", Bolus with { Concentration = 200 }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "both-roles", Bolus with { Role = "Both" }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "short-acting", Bolus with { Category = "ShortActing" }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "dialog-basal", Basal with { Peak = 0 }, record: Record.Basal(TimeSpan.Zero));
        await InsulinAsync(First, "basal-own-dia", Basal with { Dia = 20.0 }, record: Record.Basal(TimeSpan.Zero));
        await InsulinAsync(First, "basal-own-curve", Basal with { Curve = "rapid-acting" }, record: Record.Basal(TimeSpan.Zero));
        await InsulinAsync(First, "ultra-long-acting", Basal with { Category = "UltraLongActing" }, record: Record.Basal(TimeSpan.Zero));
        await InsulinAsync(First, "bolus-logged-by-hand", Bolus, record: Record.Bolus(TimeSpan.Zero) with { Source = "'manual'" });
        await InsulinAsync(First, "basal-logged-by-hand", Basal, record: Record.Basal(TimeSpan.Zero) with { Source = "NULL" });
        await InsulinAsync(First, "notes", Bolus with { Notes = "'mine'" }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "started", Bolus with { StartDate = "'2026-06-30'" }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "ended", Bolus with { EndDate = "'2026-08-30'" }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "past", Bolus with { IsCurrent = false }, record: Record.Bolus(TimeSpan.Zero));
        await InsulinAsync(First, "deleted", Bolus, deleted: true, record: Record.Bolus(TimeSpan.Zero));

        Before = await InsulinsAsync();
        await MigrateToAsync(Migration);
        AfterUp = await InsulinsAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, RetireInventedGlookoInsulinCurves.RepairSql);
        AfterSecondRun = await InsulinsAsync();

        await MigrateToAsync(PriorMigration);
        AfterDown = await InsulinsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static readonly Shape Bolus = new("Bolus", "RapidActing", 4.0, 75, "rapid-acting", 100);
    private static readonly Shape Basal = new("Basal", "LongActing", 24.0, 480, "bilinear", 100);

    private sealed record Shape(string Role, string Category, double Dia, int Peak, string Curve, int Concentration)
    {
        public string FormulationId { get; init; } = "NULL";
        public string Notes { get; init; } = "NULL";
        public string StartDate { get; init; } = "NULL";
        public string EndDate { get; init; } = "NULL";
        public bool IsCurrent { get; init; } = true;
    }

    private sealed record Record(string Table, TimeSpan After)
    {
        public string Source { get; init; } = "'glooko-connector'";

        public static Record Bolus(TimeSpan after) => new("boluses", after);

        public static Record Basal(TimeSpan after) => new("basal_injections", after);
    }

    private async Task InsulinAsync(
        Guid tenant, string name, Shape shape, bool primary = false, TimeSpan? updatedAfter = null,
        string? auditedAs = null, bool deleted = false, Record? record = null)
    {
        var id = Guid.CreateVersion7();
        var dia = shape.Dia.ToString(CultureInfo.InvariantCulture);
        var updated = Created + (updatedAfter ?? TimeSpan.Zero);
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO patient_insulins
                (id, tenant_id, name, role, insulin_category, dia, peak, curve, concentration, formulation_id,
                 notes, start_date, end_date, is_current, is_primary, sys_created_at, sys_updated_at, deleted_at)
            VALUES ('{id}', '{tenant}', '{name}', '{shape.Role}', '{shape.Category}', {dia}, {shape.Peak},
                    '{shape.Curve}', {shape.Concentration}, {shape.FormulationId}, {shape.Notes}, {shape.StartDate},
                    {shape.EndDate}, {shape.IsCurrent}, {primary}, '{Created:O}', '{updated:O}',
                    {(deleted ? "now()" : "NULL")});
            """);

        if (auditedAs is not null)
            await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
                INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, action, created_at)
                VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{auditedAs}', '{id}', 'create', '{Created:O}');
                """);

        if (record is not null)
        {
            var context = $$"""{"PatientInsulinId":"{{id}}","InsulinName":"{{name}}","Dia":{{dia}},"Peak":{{shape.Peak}}}""";
            var written = Created + record.After;
            await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, record.Table == "boluses"
                ? $"""
                    INSERT INTO boluses (id, tenant_id, "timestamp", insulin, automatic, data_source, insulin_context, sys_created_at, sys_updated_at)
                    VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{written:O}', 2, false, {record.Source}, '{context}', '{written:O}', '{written:O}');
                    """
                : $"""
                    INSERT INTO basal_injections (id, tenant_id, "timestamp", units, data_source, insulin_context, sys_created_at, sys_updated_at)
                    VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{written:O}', 20, {record.Source}, '{context}', '{written:O}', '{written:O}');
                    """);
        }
    }

    private async Task<Dictionary<string, InsulinRow>> InsulinsAsync()
    {
        var rows = new Dictionary<string, InsulinRow>();
        foreach (var tenant in new[] { First, Second })
        {
            await using var conn = new NpgsqlConnection(_migrator);
            await conn.OpenAsync();
            await conn.PinTenantAsync(tenant);
            foreach (var row in await conn.QueryAsync(
                         "SELECT name, dia, peak, curve, concentration, is_primary, sys_updated_at FROM patient_insulins",
                         r => new InsulinRow(
                             r.GetString(0), r.GetDouble(1), r.GetInt32(2), r.GetString(3), r.GetInt32(4),
                             r.GetBoolean(5), r.GetFieldValue<DateTime>(6))))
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

internal sealed record InsulinRow(
    string Name, double Dia, int Peak, string Curve, int Concentration, bool IsPrimary, DateTime SysUpdatedAt);

[Trait("Category", "Integration")]
public class RetireInventedGlookoInsulinCurvesTests(RetireInventedGlookoInsulinCurvesFixture fixture)
    : IClassFixture<RetireInventedGlookoInsulinCurvesFixture>
{
    [Fact]
    public void Up_clears_the_invented_duration_and_primary_flag_of_each_matching_insulin_in_its_own_tenant()
    {
        foreach (var name in RetireInventedGlookoInsulinCurvesFixture.Repaired)
        {
            var before = fixture.Before[name];
            fixture.AfterUp[name].Should().BeEquivalentTo(
                before with { Dia = 0, Peak = 0, IsPrimary = false },
                o => o.Excluding(r => r.SysUpdatedAt),
                name);
            fixture.AfterUp[name].SysUpdatedAt.Should().BeAfter(before.SysUpdatedAt, name);
        }
    }

    [Fact]
    public void Up_leaves_every_insulin_that_misses_a_part_of_the_marker_as_it_was()
    {
        var untouched = fixture.Before.Keys.Except(RetireInventedGlookoInsulinCurvesFixture.Repaired).ToList();

        untouched.Should().HaveCount(25);
        using var scope = new AssertionScope();
        foreach (var name in untouched)
            fixture.AfterUp[name].Should().Be(fixture.Before[name], name);
    }

    [Fact]
    public void Running_it_again_changes_nothing() =>
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);

    [Fact]
    public void Down_leaves_the_repair_in_place() =>
        fixture.AfterDown.Should().BeEquivalentTo(fixture.AfterUp);
}
