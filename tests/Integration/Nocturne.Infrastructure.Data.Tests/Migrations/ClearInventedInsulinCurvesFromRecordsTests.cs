using System.Globalization;
using System.Text.Json;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>ClearInventedInsulinCurvesFromRecords</c> on a real PostgreSQL as the migrator, over two
/// tenants holding dose records and insulins in each shape a rule takes, beside ones that each miss a
/// part of it. Counts each rule with its dry run first, then runs its SQL again, and takes it down.
/// </summary>
public class ClearInventedInsulinCurvesFromRecordsFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261203072317_RetireInventedGlookoInsulinCurves";
    private const string Migration = "20261204033212_ClearInventedInsulinCurvesFromRecords";

    internal static readonly Guid First = Guid.Parse("c1111111-1111-7111-8111-111111114997");
    internal static readonly Guid Second = Guid.Parse("c2222222-2222-7222-8222-222222224997");

    private const string Glooko = "'glooko-connector'";
    private const string FallbackInsulin = "fallback-insulins";
    private const string FallbackGlookoRecord = "fallback-glooko-records";
    private const string FallbackOtherRecord = "fallback-other-records";
    private const string GlookoBolus = "glooko-boluses";
    private const string GlookoBasalInjection = "glooko-basal-injections";
    private const string Copied = "copied-records";

    private static readonly DateTime Created = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Curve BolusCurve = new(4.0, 75, "rapid-acting", 100);
    private static readonly Curve BasalCurve = new(24.0, 480, "bilinear", 100);
    private static readonly Curve NovoRapidU10 = new(4.0, 75, "rapid-acting", 10);
    private static readonly Curve HumalogU200 = new(4.0, 75, "rapid-acting", 200);
    private static readonly Curve HumulinRU500 = new(5.0, 90, "bilinear", 500);

    private string _migrator = string.Empty;
    private readonly Dictionary<string, (Guid Tenant, string Table, Guid Id)> _records = [];
    private readonly Dictionary<string, (Guid Tenant, Guid Id)> _insulins = [];

    internal Dictionary<string, (Guid Tenant, string Rule)> Expected { get; } = [];

    internal Dictionary<string, RecordRow> RecordsBefore { get; private set; } = [];
    internal Dictionary<string, RecordRow> RecordsAfterUp { get; private set; } = [];
    internal Dictionary<string, RecordRow> RecordsAfterSecondRun { get; private set; } = [];
    internal Dictionary<string, RecordRow> RecordsAfterDown { get; private set; } = [];
    internal Dictionary<string, PatientInsulinRow> InsulinsBefore { get; private set; } = [];
    internal Dictionary<string, PatientInsulinRow> InsulinsAfterUp { get; private set; } = [];
    internal Dictionary<string, PatientInsulinRow> InsulinsAfterSecondRun { get; private set; } = [];
    internal Dictionary<string, PatientInsulinRow> InsulinsAfterDown { get; private set; } = [];
    internal List<string> DryRunNotices { get; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "clear_invented_insulin_curves");
        _migrator = database.MigratorConnectionString;

        await NpgsqlTestCommands.SeedTenantAsync(_migrator, First);
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Second);

        await SeedFallbackInsulinsAsync();
        await SeedGlookoRecordsAsync();
        await SeedCopiedRecordsAsync();

        RecordsBefore = await RecordsAsync();
        InsulinsBefore = await InsulinsAsync();

        await using (var conn = await NpgsqlTestCommands.OpenAsync(_migrator))
        {
            conn.Notice += (_, e) => DryRunNotices.Add(e.Notice.MessageText);
            await conn.ExecuteAsync(ClearInventedInsulinCurvesFromRecords.DryRunSql);
        }

        await MigrateToAsync(Migration);
        RecordsAfterUp = await RecordsAsync();
        InsulinsAfterUp = await InsulinsAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, ClearInventedInsulinCurvesFromRecords.RepairSql);
        RecordsAfterSecondRun = await RecordsAsync();
        InsulinsAfterSecondRun = await InsulinsAsync();

        await MigrateToAsync(PriorMigration);
        RecordsAfterDown = await RecordsAsync();
        InsulinsAfterDown = await InsulinsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task SeedFallbackInsulinsAsync()
    {
        var u10 = await InsulinAsync(First, "fallback-u10", Fallback("novorapid-u10", "NovoRapid U10 (Insulin Aspart)", NovoRapidU10), primary: true, rule: FallbackInsulin);
        await RecordAsync(First, "fallback-u10-glooko", "boluses", Glooko, u10, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromMinutes(1), insulinType: "Insulin Lispro", rule: FallbackGlookoRecord);
        await RecordAsync(First, "fallback-u10-copied-temp-basal", "temp_basals", "'loop'", u10, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromDays(2), rule: FallbackOtherRecord);
        await RecordAsync(First, "fallback-u10-person-set", "boluses", Glooko, u10, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10 with { Dia = 4.5 }, TimeSpan.FromDays(3));

        var u10Unnamed = await InsulinAsync(First, "fallback-u10-unnamed", Fallback("novorapid-u10", "NovoRapid U10 (Insulin Aspart)", NovoRapidU10), rule: FallbackInsulin);
        await RecordAsync(First, "fallback-u10-unnamed-glooko", "boluses", Glooko, u10Unnamed, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromMinutes(1), rule: FallbackGlookoRecord);

        var lispro = await InsulinAsync(First, "fallback-lispro", Fallback("humalog-u200", "Humalog U200 (Insulin Lispro)", HumalogU200), rule: FallbackInsulin);
        await RecordAsync(First, "fallback-lispro-glooko", "boluses", Glooko, lispro, "Humalog U200 (Insulin Lispro)", HumalogU200, TimeSpan.FromMinutes(2), insulinType: "Lispro Junior KwikPen", rule: FallbackGlookoRecord);

        var genuine = await InsulinAsync(First, "genuine-u200", Fallback("humalog-u200", "Humalog U200 (Insulin Lispro)", HumalogU200));
        await RecordAsync(First, "genuine-u200-glooko", "boluses", Glooko, genuine, "Humalog U200 (Insulin Lispro)", HumalogU200, TimeSpan.FromMinutes(1), insulinType: "HumalogU200®");

        var basalU10 = await InsulinAsync(First, "fallback-basal-u10", Fallback("novorapid-u10", "NovoRapid U10 (Insulin Aspart)", NovoRapidU10) with { Role = "Basal" }, rule: FallbackInsulin);
        await RecordAsync(First, "fallback-basal-u10-glooko", "basal_injections", Glooko, basalU10, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromMinutes(1), rule: FallbackGlookoRecord);

        var basalShort = await InsulinAsync(First, "fallback-basal-short", Fallback("humulin-r-u500", "Humulin R U500 (Regular)", HumulinRU500) with { Role = "Basal", Category = "ShortActing" }, rule: FallbackInsulin);
        await RecordAsync(First, "fallback-basal-short-glooko", "basal_injections", Glooko, basalShort, "Humulin R U500 (Regular)", HumulinRU500, TimeSpan.FromMinutes(1), rule: FallbackGlookoRecord);

        var lantus = await InsulinAsync(First, "genuine-lantus", Fallback("lantus", "Lantus (Insulin Glargine)", BasalCurve) with { Role = "Basal", Category = "LongActing" });
        await RecordAsync(First, "genuine-lantus-glooko", "basal_injections", Glooko, lantus, "Lantus (Insulin Glargine)", BasalCurve, TimeSpan.FromMinutes(1));

        var edited = await InsulinAsync(First, "fallback-edited", Fallback("novorapid-u10", "NovoRapid U10 (Insulin Aspart)", NovoRapidU10), updatedAfter: TimeSpan.FromDays(1));
        await RecordAsync(First, "fallback-edited-glooko", "boluses", Glooko, edited, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromMinutes(1), insulinType: "Insulin Lispro");

        var audited = await InsulinAsync(First, "fallback-audited", Fallback("novorapid-u10", "NovoRapid U10 (Insulin Aspart)", NovoRapidU10), audited: true);
        await RecordAsync(First, "fallback-audited-glooko", "boluses", Glooko, audited, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromMinutes(1), insulinType: "Insulin Lispro");

        var logged = await InsulinAsync(First, "fallback-logged-by-hand", Fallback("novorapid-u10", "NovoRapid U10 (Insulin Aspart)", NovoRapidU10));
        await RecordAsync(First, "fallback-logged-by-hand-manual", "boluses", "'manual'", logged, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromMinutes(1), insulinType: "Insulin Lispro");

        var unnamed = await InsulinAsync(First, "fallback-unnamed-bolus", Fallback("humalog-u200", "Humalog U200 (Insulin Lispro)", HumalogU200));
        await RecordAsync(First, "fallback-unnamed-bolus-glooko", "boluses", Glooko, unnamed, "Humalog U200 (Insulin Lispro)", HumalogU200, TimeSpan.FromMinutes(1));

        var late = await InsulinAsync(First, "fallback-late-record", Fallback("novorapid-u10", "NovoRapid U10 (Insulin Aspart)", NovoRapidU10));
        await RecordAsync(First, "fallback-late-record-glooko", "boluses", Glooko, late, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromHours(1), insulinType: "Insulin Lispro");

        var ownValues = await InsulinAsync(First, "fallback-own-values", Fallback("novorapid-u10", "NovoRapid U10 (Insulin Aspart)", NovoRapidU10 with { Dia = 3.0 }));
        await RecordAsync(First, "fallback-own-values-glooko", "boluses", Glooko, ownValues, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromMinutes(1), insulinType: "Insulin Lispro");

        var second = await InsulinAsync(Second, "second-fallback", Fallback("novorapid-u10", "NovoRapid U10 (Insulin Aspart)", NovoRapidU10), rule: FallbackInsulin);
        await RecordAsync(Second, "second-fallback-glooko", "boluses", Glooko, second, "NovoRapid U10 (Insulin Aspart)", NovoRapidU10, TimeSpan.FromMinutes(1), insulinType: "Insulin Lispro", rule: FallbackGlookoRecord);
    }

    private async Task SeedGlookoRecordsAsync()
    {
        var retiredBolus = await InsulinAsync(First, "retired-bolus", Retired("Kirsty", "Bolus"));
        var retiredBasal = await InsulinAsync(First, "retired-basal", Retired("Long Acting Pen", "Basal"));
        var own = await InsulinAsync(First, "own-bolus", Own("My Aspart", 5.0), audited: true);
        var linked = await InsulinAsync(First, "formulation-bolus", Own("Pump Aspart", 4.0) with { FormulationId = "'novorapid'" });

        await RecordAsync(First, "unknown-bolus", "boluses", Glooko, Guid.Empty, "Unknown", BolusCurve, TimeSpan.Zero, rule: GlookoBolus);
        await RecordAsync(First, "unknown-basal", "basal_injections", Glooko, Guid.Empty, "Unknown", BasalCurve, TimeSpan.Zero, rule: GlookoBasalInjection);
        await RecordAsync(First, "retired-glooko-bolus", "boluses", Glooko, retiredBolus, "Kirsty", BolusCurve, TimeSpan.Zero, rule: GlookoBolus);
        await RecordAsync(First, "retired-glooko-basal", "basal_injections", Glooko, retiredBasal, "Long Acting Pen", BasalCurve, TimeSpan.Zero, rule: GlookoBasalInjection);
        await RecordAsync(First, "own-insulin-glooko-bolus", "boluses", Glooko, own, "My Aspart", BolusCurve, TimeSpan.Zero, rule: GlookoBolus);
        await RecordAsync(First, "alias-mix-glooko-bolus", "boluses", Glooko, Guid.Empty, "NovoLog Mix 70/30", BolusCurve, TimeSpan.Zero, rule: GlookoBolus);
        await RecordAsync(First, "alias-inside-a-word-glooko-bolus", "boluses", Glooko, Guid.Empty, "NovoLogic", BolusCurve, TimeSpan.Zero, rule: GlookoBolus);
        await RecordAsync(First, "basal-alias-on-a-glooko-bolus", "boluses", Glooko, Guid.Empty, "Basaglar", BolusCurve, TimeSpan.Zero, rule: GlookoBolus);
        await RecordAsync(First, "custom-glooko-bolus", "boluses", Glooko, Guid.Empty, "Custom", BolusCurve, TimeSpan.Zero, rule: GlookoBolus);
        await RecordAsync(Second, "second-unknown-bolus", "boluses", Glooko, Guid.Empty, "Unknown", BolusCurve, TimeSpan.Zero, rule: GlookoBolus);

        await RecordAsync(First, "formulation-glooko-bolus", "boluses", Glooko, linked, "Pump Aspart", BolusCurve, TimeSpan.Zero);
        await RecordAsync(First, "catalogue-name-glooko-bolus", "boluses", Glooko, Guid.Empty, "Humalog (Insulin Lispro)", BolusCurve, TimeSpan.Zero);
        await RecordAsync(First, "catalogue-name-in-capitals-glooko-bolus", "boluses", Glooko, Guid.Empty, "NOVORAPID (INSULIN ASPART)", BolusCurve, TimeSpan.Zero);
        await RecordAsync(First, "catalogue-name-glooko-basal", "basal_injections", Glooko, Guid.Empty, "Lantus (Insulin Glargine)", BasalCurve, TimeSpan.Zero);
        await RecordAsync(First, "alias-glooko-bolus", "boluses", Glooko, Guid.Empty, "NovoLog®", BolusCurve, TimeSpan.Zero);
        await RecordAsync(First, "alias-glooko-basal", "basal_injections", Glooko, Guid.Empty, "basaglar KwikPen", BasalCurve, TimeSpan.Zero);
        await RecordAsync(First, "person-set-glooko-bolus", "boluses", Glooko, Guid.Empty, "Unknown", BolusCurve with { Dia = 4.5 }, TimeSpan.Zero);
        await RecordAsync(First, "basal-curve-on-a-glooko-bolus", "boluses", Glooko, Guid.Empty, "Unknown", BasalCurve, TimeSpan.Zero);
        await RecordAsync(First, "u200-on-a-glooko-bolus", "boluses", Glooko, Guid.Empty, "Unknown", BolusCurve with { Concentration = 200 }, TimeSpan.Zero);
        await RecordAsync(First, "manual-unknown-bolus", "boluses", "'manual'", Guid.Empty, "Unknown", BolusCurve, TimeSpan.Zero);
        await RecordAsync(Second, "second-person-set-glooko-bolus", "boluses", Glooko, Guid.Empty, "Unknown", BolusCurve with { Dia = 4.5 }, TimeSpan.Zero);
    }

    private async Task SeedCopiedRecordsAsync()
    {
        var retiredBolus = _insulins["retired-bolus"].Id;
        var retiredBasal = _insulins["retired-basal"].Id;
        var realTime = await InsulinAsync(First, "real-time-bolus", Own("Lispro Pen", 5.0));
        var edited = await InsulinAsync(First, "edited-retired-bolus", Retired("Edited Pen", "Bolus"), audited: true);
        var linked = await InsulinAsync(First, "formulation-with-the-retired-shape", Retired("Linked Pen", "Bolus") with { FormulationId = "'novorapid'" });

        await RecordAsync(First, "copied-temp-basal", "temp_basals", "'loop'", retiredBolus, "Kirsty", BolusCurve, TimeSpan.FromDays(1), rule: Copied);
        await RecordAsync(First, "copied-bolus", "boluses", "NULL", retiredBolus, "Kirsty", BolusCurve, TimeSpan.FromDays(1), rule: Copied);
        await RecordAsync(First, "copied-basal-injection", "basal_injections", "'manual'", retiredBasal, "Long Acting Pen", BasalCurve, TimeSpan.FromDays(1), rule: Copied);

        await RecordAsync(First, "copied-from-a-real-action-time", "temp_basals", "'loop'", realTime, "Lispro Pen", BolusCurve, TimeSpan.FromDays(1));
        await RecordAsync(First, "copied-from-an-edited-insulin", "temp_basals", "'loop'", edited, "Edited Pen", BolusCurve, TimeSpan.FromDays(1));
        await RecordAsync(First, "copied-from-an-insulin-with-a-formulation", "temp_basals", "'loop'", linked, "Linked Pen", BolusCurve, TimeSpan.FromDays(1));
        await RecordAsync(First, "copied-under-another-name", "temp_basals", "'loop'", retiredBolus, "Another Pen", BolusCurve, TimeSpan.FromDays(1));
        await RecordAsync(First, "copied-with-the-other-roles-curve", "temp_basals", "'loop'", retiredBolus, "Kirsty", BasalCurve, TimeSpan.FromDays(1));
    }

    private sealed record Curve(double Dia, int Peak, string Name, int Concentration);

    private sealed record Insulin(string Name, string Role, string Category, Curve Curve)
    {
        public string FormulationId { get; init; } = "NULL";
    }

    private static Insulin Fallback(string formulation, string name, Curve curve) =>
        new(name, "Bolus", "RapidActing", curve) { FormulationId = $"'{formulation}'" };

    private static Insulin Retired(string name, string role) => role == "Bolus"
        ? new(name, role, "RapidActing", new Curve(0, 0, "rapid-acting", 100))
        : new(name, role, "LongActing", new Curve(0, 0, "bilinear", 100));

    private static Insulin Own(string name, double dia) =>
        new(name, "Bolus", "RapidActing", new Curve(dia, 75, "rapid-acting", 100));

    private async Task<Guid> InsulinAsync(
        Guid tenant, string label, Insulin insulin, bool primary = false, TimeSpan? updatedAfter = null,
        bool audited = false, string? rule = null)
    {
        var id = Guid.CreateVersion7();
        var updated = Created + (updatedAfter ?? (insulin.Curve.Dia == 0 ? TimeSpan.FromDays(1) : TimeSpan.Zero));
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO patient_insulins
                (id, tenant_id, name, role, insulin_category, dia, peak, curve, concentration, formulation_id,
                 is_current, is_primary, sys_created_at, sys_updated_at)
            VALUES ('{id}', '{tenant}', '{insulin.Name}', '{insulin.Role}', '{insulin.Category}',
                    {insulin.Curve.Dia.ToString(CultureInfo.InvariantCulture)}, {insulin.Curve.Peak}, '{insulin.Curve.Name}',
                    {insulin.Curve.Concentration}, {insulin.FormulationId}, true, {primary}, '{Created:O}', '{updated:O}');
            """);

        if (audited)
            await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
                INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, action, created_at)
                VALUES ('{Guid.CreateVersion7()}', '{tenant}', 'PatientInsulin', '{id}', 'update', '{Created:O}');
                """);

        _insulins[label] = (tenant, id);
        if (rule is not null)
            Expected[label] = (tenant, rule);
        return id;
    }

    private async Task RecordAsync(
        Guid tenant, string label, string table, string source, Guid insulin, string name, Curve curve,
        TimeSpan after, string? insulinType = null, string? rule = null)
    {
        var id = Guid.CreateVersion7();
        var written = Created + after;
        var context = JsonSerializer.Serialize(new TreatmentInsulinContext
        {
            PatientInsulinId = insulin,
            InsulinName = name,
            Dia = curve.Dia,
            Peak = curve.Peak,
            Curve = curve.Name,
            Concentration = curve.Concentration,
        });
        var type = insulinType is null ? "NULL" : $"'{insulinType}'";
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, table switch
        {
            "boluses" => $"""
                INSERT INTO boluses (id, tenant_id, "timestamp", insulin, automatic, data_source, insulin_type, insulin_context, sys_created_at, sys_updated_at)
                VALUES ('{id}', '{tenant}', '{written:O}', 2, false, {source}, {type}, '{context}', '{written:O}', '{written:O}');
                """,
            "basal_injections" => $"""
                INSERT INTO basal_injections (id, tenant_id, "timestamp", units, data_source, insulin_context, sys_created_at, sys_updated_at)
                VALUES ('{id}', '{tenant}', '{written:O}', 20, {source}, '{context}', '{written:O}', '{written:O}');
                """,
            _ => $"""
                INSERT INTO temp_basals (id, tenant_id, start_timestamp, origin, rate, data_source, insulin_context, sys_created_at, sys_updated_at)
                VALUES ('{id}', '{tenant}', '{written:O}', 'Algorithm', 1.0, {source}, '{context}', '{written:O}', '{written:O}');
                """,
        });

        _records[label] = (tenant, table, id);
        if (rule is not null)
            Expected[label] = (tenant, rule);
    }

    private async Task<Dictionary<string, RecordRow>> RecordsAsync()
    {
        var rows = new Dictionary<string, RecordRow>();
        foreach (var (label, (tenant, table, id)) in _records)
        {
            var row = await NpgsqlTestCommands.QueryAsTenantAsync(_migrator, tenant,
                $"SELECT insulin_context::text, sys_updated_at FROM {table} WHERE id = '{id}'",
                r => new RecordRow(Keys(r.GetString(0)), r.GetFieldValue<DateTime>(1)));
            rows[label] = row.Single();
        }

        return rows;
    }

    private static Dictionary<string, string> Keys(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!
            .ToDictionary(p => p.Key, p => p.Value.GetRawText());

    private async Task<Dictionary<string, PatientInsulinRow>> InsulinsAsync()
    {
        var rows = new Dictionary<string, PatientInsulinRow>();
        foreach (var (label, (tenant, id)) in _insulins)
        {
            var row = await NpgsqlTestCommands.QueryAsTenantAsync(_migrator, tenant,
                $"""
                SELECT name, role, insulin_category, dia, peak, curve, concentration, formulation_id, is_primary, sys_updated_at
                FROM patient_insulins WHERE id = '{id}'
                """,
                r => new PatientInsulinRow(
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetDouble(3), r.GetInt32(4), r.GetString(5),
                    r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetBoolean(8), r.GetFieldValue<DateTime>(9)));
            rows[label] = row.Single();
        }

        return rows;
    }

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

internal sealed record RecordRow(Dictionary<string, string> Context, DateTime SysUpdatedAt);

internal sealed record PatientInsulinRow(
    string Name, string Role, string Category, double Dia, int Peak, string Curve, int Concentration,
    string? FormulationId, bool IsPrimary, DateTime SysUpdatedAt);

[Trait("Category", "Integration")]
public class ClearInventedInsulinCurvesFromRecordsTests(ClearInventedInsulinCurvesFromRecordsFixture fixture)
    : IClassFixture<ClearInventedInsulinCurvesFromRecordsFixture>
{
    private IEnumerable<string> ClearedRecords => fixture.RecordsBefore.Keys.Where(fixture.Expected.ContainsKey);

    private IEnumerable<string> RepairedInsulins => fixture.InsulinsBefore.Keys.Where(fixture.Expected.ContainsKey);

    [Fact]
    public void Up_sets_the_duration_and_peak_of_each_matching_record_to_zero_and_keeps_its_other_keys()
    {
        ClearedRecords.Should().HaveCount(20);
        using var scope = new AssertionScope();
        foreach (var label in ClearedRecords)
        {
            var before = fixture.RecordsBefore[label];
            var expected = new Dictionary<string, string>(before.Context) { ["Dia"] = "0", ["Peak"] = "0" };
            fixture.RecordsAfterUp[label].Context.Should().BeEquivalentTo(expected, label);
            fixture.RecordsAfterUp[label].SysUpdatedAt.Should().BeAfter(before.SysUpdatedAt, label);
        }
    }

    [Fact]
    public void Up_leaves_every_record_that_misses_a_part_of_a_rule_as_it_was()
    {
        var untouched = fixture.RecordsBefore.Keys.Except(ClearedRecords).ToList();

        untouched.Should().HaveCount(25);
        using var scope = new AssertionScope();
        foreach (var label in untouched)
            fixture.RecordsAfterUp[label].Should().BeEquivalentTo(fixture.RecordsBefore[label], label);
    }

    [Fact]
    public void Up_retires_each_insulin_the_first_word_fallback_created_and_keeps_its_name()
    {
        RepairedInsulins.Should().BeEquivalentTo(
            ["fallback-u10", "fallback-u10-unnamed", "fallback-lispro", "fallback-basal-u10", "fallback-basal-short", "second-fallback"]);
        using var scope = new AssertionScope();
        foreach (var label in RepairedInsulins)
        {
            var before = fixture.InsulinsBefore[label];
            var bolus = before.Role == "Bolus";
            fixture.InsulinsAfterUp[label].Should().BeEquivalentTo(
                before with
                {
                    Category = bolus ? "RapidActing" : "LongActing",
                    Dia = 0,
                    Peak = 0,
                    Curve = bolus ? "rapid-acting" : "bilinear",
                    Concentration = 100,
                    FormulationId = null,
                    IsPrimary = false,
                },
                o => o.Excluding(r => r.SysUpdatedAt),
                label);
            fixture.InsulinsAfterUp[label].SysUpdatedAt.Should().BeAfter(before.SysUpdatedAt, label);
        }
    }

    [Fact]
    public void Up_leaves_every_other_insulin_as_it_was()
    {
        using var scope = new AssertionScope();
        foreach (var label in fixture.InsulinsBefore.Keys.Except(RepairedInsulins))
            fixture.InsulinsAfterUp[label].Should().Be(fixture.InsulinsBefore[label], label);
    }

    [Fact]
    public void The_dry_run_counts_what_each_rule_changes_in_each_tenant()
    {
        var expected = fixture.Expected.Values
            .GroupBy(e => e)
            .Select(g => $"{g.Key.Tenant} {g.Key.Rule} {g.Count()}");

        fixture.DryRunNotices.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.RecordsAfterSecondRun.Should().BeEquivalentTo(fixture.RecordsAfterUp);
        fixture.InsulinsAfterSecondRun.Should().BeEquivalentTo(fixture.InsulinsAfterUp);
    }

    [Fact]
    public void Down_leaves_the_repair_in_place()
    {
        fixture.RecordsAfterDown.Should().BeEquivalentTo(fixture.RecordsAfterUp);
        fixture.InsulinsAfterDown.Should().BeEquivalentTo(fixture.InsulinsAfterUp);
    }
}

public class ClearInventedInsulinCurvesFromRecordsCatalogueTests
{
    [Fact]
    public void Its_bolus_names_and_aliases_are_the_catalogues_insulins_that_carry_the_invented_bolus_curve()
    {
        var carrying = Carrying(4.0, 75, "rapid-acting");

        ClearInventedInsulinCurvesFromRecords.BolusCurveNames.Should().BeEquivalentTo(carrying.Select(f => f.Name));
        ClearInventedInsulinCurvesFromRecords.BolusCurveAliases.Should().BeEquivalentTo(carrying.SelectMany(f => f.Aliases));
    }

    [Fact]
    public void Its_basal_names_and_aliases_are_the_catalogues_insulins_that_carry_the_invented_basal_curve()
    {
        var carrying = Carrying(24.0, 480, "bilinear");

        ClearInventedInsulinCurvesFromRecords.BasalCurveNames.Should().BeEquivalentTo(carrying.Select(f => f.Name));
        ClearInventedInsulinCurvesFromRecords.BasalCurveAliases.Should().BeEquivalentTo(carrying.SelectMany(f => f.Aliases));
    }

    private static List<InsulinFormulation> Carrying(double dia, int peak, string curve) =>
        InsulinCatalog.GetAll()
            .Where(f => f.Id != InsulinCatalog.CustomId
                && f.DefaultDia == dia && f.DefaultPeak == peak && f.Curve == curve && f.Concentration == 100)
            .ToList();
}
