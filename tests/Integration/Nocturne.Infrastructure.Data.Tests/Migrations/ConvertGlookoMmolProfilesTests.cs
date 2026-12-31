using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <see cref="ConvertGlookoMmolProfiles"/> on a real PostgreSQL as the migrator. Each case is a tenant of its own,
/// and all of them use the same document ids. Then it runs again, is undone, and is applied once more.
/// </summary>
public class ConvertGlookoMmolProfilesFixture : IAsyncLifetime
{
    private const string Previous = "20261231111706_LeadCatalogAndDeletedRowIndexesWithTheTenant";
    private const string Migration = "20261231134557_ConvertGlookoMmolProfiles";
    private const int Many = 5_000;

    internal const string Corrected = """{"correctedHere": true}""";
    private const string IsfIsMgdl = """{"isfIsMgdl": true}""";

    internal static readonly string[] Tables = ["therapy_settings", "sensitivity_schedules", "target_range_schedules"];

    internal static readonly DateTime Written = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// The rows of one store: settings, and each schedule unless null. Blocks are separated by a space, and the low and
    /// the high of a target by a hyphen. A copy is a version entered in Nocturne, whose <c>Document</c> stands for its
    /// correlation id. <c>TypedIsf</c> and <c>TypedTarget</c> are values an audited edit once gave the schedule, and
    /// <c>IsfChanged</c> says that it changed after it was written.
    /// </summary>
    internal sealed record Store(
        string Name, string? Target, string? Isf, string? Units = "mg/dL", string Source = "glooko-connector",
        string Document = "glooko_1", bool Deleted = false, bool SettingsDeleted = false,
        bool SchedulesDeleted = false, bool IsfChanged = false, string? TargetProperties = null,
        string? IsfProperties = null, string? SettingsProperties = null, string? TypedIsf = null, string? TypedTarget = null,
        string? TargetJson = null);

    internal sealed record Case(string Name, Store[] Stores, string Expected)
    {
        public Guid Tenant { get; } = Guid.NewGuid();
    }

    private static Store Copied(string? target, string? isf, string document = "copy_1", string name = "Mine") =>
        new(name, target, isf, Source: "manual", Document: document);

    private const string Raw = "5.5-7 6-6";

    internal static readonly Case[] Cases =
    [
        new("AWholeDocument", [new("Day", Raw, "3.5 3.2")], "Day mmol/L 99-126 108-108 | 63 58"),
        new("TheSensitivityOfAnotherStoreOfTheDocument",
            [new("Day", Raw, null), new("Night", null, "3.5"), new("Rest", null, null)],
            "Day mmol/L 99-126 108-108 | ; Night mmol/L  | 63; Rest mmol/L  | "),
        new("ASensitivityOfAnotherDocument",
            [new("Day", Raw, "3.5"), new("Day", null, "3.5", Document: "glooko_2")],
            "Day mmol/L 99-126 108-108 | 63; Day mg/dL  | 3.5"),
        new("TheEdgesOfTheBand", [new("Day", "0.5-22.2", "0.5 10.8 22.2")], "Day mmol/L 9-400 | 9 195 400"),
        new("ZeroBesideMmol", [new("Day", "0-0 5.5-7", "3.5 0")], "Day mmol/L 0-0 99-126 | 63 0"),
        new("ACorrectionTheImportWroteOver", [new("Day", Raw, "3.5", TypedIsf: "63", TypedTarget: "99-126", IsfChanged: true)], "Day mmol/L 99-126 108-108 | 63"),
        new("ACorrectedTargetOfAnotherStore",
            [new("Day", Raw, "3.5"), new("Night", "99-126", "3", TargetProperties: Corrected)],
            "Day mg/dL 5.5-7 6-6 | 3.5; Night mg/dL 99-126 | 3"),
        new("AnEmptyTargetSchedule", [new("Day", Raw, null), new("Night", "", "3.5")], "Day mmol/L 99-126 108-108 | ; Night mmol/L  | 63"),

        new("ASensitivityAPersonTyped", [new("Day", Raw, "20", TypedIsf: "20")], "Day mg/dL 99-126 108-108 | 20"),
        new("ACorrectedSensitivity", [new("Day", Raw, "20", IsfProperties: Corrected)], "Day mg/dL 99-126 108-108 | 20"),
        new("ASensitivityItsOwnerSaysIsMgdl", [new("Day", Raw, "20", SettingsProperties: IsfIsMgdl)], "Day mg/dL 5.5-7 6-6 | 20"),
        new("ASensitivityInBothUnits", [new("Day", Raw, "3.5 54")], "Day mg/dL 5.5-7 6-6 | 3.5 54"),
        new("ASensitivityOverTheBand", [new("Day", Raw, "22.3")], "Day mg/dL 5.5-7 6-6 | 22.3"),
        new("ASensitivityUnderTheBand", [new("Day", Raw, "0.4")], "Day mg/dL 5.5-7 6-6 | 0.4"),

        new("AChangeWithNoRecord", [new("Day", Raw, "2.5", IsfChanged: true)], "Day mmol/L 99-126 108-108 | 45"),
        new("AChangeWithNoRecordUnderTheLowestMgdlValue", [new("Day", Raw, "8.9", IsfChanged: true)], "Day mmol/L 99-126 108-108 | 160"),
        new("AChangeWithNoRecordAtTheLowestMgdlValue", [new("Day", Raw, "9", IsfChanged: true)], "Day mg/dL 5.5-7 6-6 | 9"),
        new("AChangeWithNoRecordOverTheLowestMgdlValue", [new("Day", Raw, "12", IsfChanged: true)], "Day mg/dL 5.5-7 6-6 | 12"),
        new("AChangeWithNoRecordThatCanBeOfOneBlock", [new("Day", Raw, "16 0.6", IsfChanged: true)], "Day mg/dL 5.5-7 6-6 | 16 0.6"),
        new("AChangeOfACopyWithNoRecord",
            [new("Day", Raw, "2.5"), Copied(Raw, "2.5") with { IsfChanged = true }],
            "Day mmol/L 99-126 108-108 | 45; Mine mg/dL 99-126 108-108 | 45"),
        new("AChangeOfACopyWithNoRecordOverTheLowestMgdlValue",
            [new("Day", Raw, "12"), Copied(Raw, "12") with { IsfChanged = true }],
            "Day mmol/L 99-126 108-108 | 216; Mine mg/dL 5.5-7 6-6 | 12"),
        new("ASensitivityCorrectedInOneBlock", [new("Day", Raw, "3.5 54", IsfProperties: Corrected)], "Day mg/dL 5.5-7 6-6 | 3.5 54"),
        new("AHighSensitivityCorrectedInOneBlock", [new("Day", Raw, "180 12", IsfProperties: Corrected)], "Day mg/dL 5.5-7 6-6 | 180 12"),
        new("ASensitivityAPersonConfirmedInAnotherDocument",
            [new("Day", Raw, "20", IsfProperties: Corrected), new("Day", Raw, "20", Document: "glooko_2"), Copied(Raw, "20")],
            "Day mg/dL 99-126 108-108 | 20; Day mg/dL 5.5-7 6-6 | 20; Mine mg/dL 5.5-7 6-6 | 20"),
        new("ASensitivityWrittenAgainInMmol", [new("Day", Raw, "3.5", TypedIsf: "3.5")], "Day mg/dL 5.5-7 6-6 | 3.5"),
        new("ATargetWrittenAgainInMmol",
            [new("Day", Raw, "63", TypedTarget: Raw, TypedIsf: "63"), new("Night", Raw, "3.5")],
            "Day mg/dL 5.5-7 6-6 | 63; Night mg/dL 5.5-7 6-6 | 3.5"),
        new("ASensitivityItsOwnerSaysIsMgdlInAnotherDocument",
            [new("Day", Raw, "20", SettingsProperties: IsfIsMgdl), new("Day", Raw, "20", Document: "glooko_2")],
            "Day mg/dL 5.5-7 6-6 | 20; Day mg/dL 5.5-7 6-6 | 20"),
        new("ACopyOfADocumentInDoubt",
            [new("Day", Raw, "3.5"), new("Night", "100-120", "50"), new("Rest", null, "20"), Copied(Raw, "20")],
            "Day mg/dL 5.5-7 6-6 | 3.5; Night mg/dL 100-120 | 50; Rest mg/dL  | 20; Mine mg/dL 5.5-7 6-6 | 20"),
        new("ADocumentInBothUnits",
            [new("Day", Raw, "3.5"), new("Night", "100-120", "50"), new("Rest", null, "20")],
            "Day mg/dL 5.5-7 6-6 | 3.5; Night mg/dL 100-120 | 50; Rest mg/dL  | 20"),

        new("MgdlSettings", [new("Day", "100-120", "50")], "Day mg/dL 100-120 | 50"),
        new("MgdlSettingsWithALowSensitivity", [new("Day", "100-120", "20")], "Day mg/dL 100-120 | 20"),
        new("ASensitivityWithoutATarget", [new("Day", null, "3.5")], "Day mg/dL  | 3.5"),
        new("ATargetOfZero", [new("Day", "0-0", "3.5")], "Day mg/dL 0-0 | 3.5"),
        new("ATargetInBothUnits", [new("Day", "5.5-108", "3.5")], "Day mg/dL 5.5-108 | 3.5"),
        new("ABlockInMgdl", [new("Day", "5.5-7 90-120", "3.5")], "Day mg/dL 5.5-7 90-120 | 3.5"),
        new("ATargetUnderTheBand", [new("Day", "0.4-6", "3.5")], "Day mg/dL 0.4-6 | 3.5"),
        new("ATargetOverTheBand", [new("Day", "5-22.3", "3.5")], "Day mg/dL 5-22.3 | 3.5"),
        new("ACorrectedTarget", [new("Day", "99-126", "3.5", TargetProperties: Corrected)], "Day mg/dL 99-126 | 3.5"),
        new("ATargetAPersonTypedInTheBand", [new("Day", "5.5-7", "3.5", TypedTarget: "5.5-7")], "Day mg/dL 5.5-7 | 3.5"),
        new("ATargetWithOuterBounds",
            [new("Day", null, "3.5", TargetJson: """[{"Time":"00:00","Low":5.5,"High":7,"TimeAsSeconds":0,"VeryLow":54}]""")],
            "Day mg/dL 5.5-7 | 3.5"),
        new("ATargetAsText",
            [new("Day", null, "3.5", TargetJson: """[{"Time":"00:00","Low":"5.5","High":7,"TimeAsSeconds":0}]""")],
            "Day mg/dL 5.5-7 | 3.5"),
        new("AMmolLabel", [new("Day", Raw, "3.5", Units: "mmol/L")], "Day mmol/L 5.5-7 6-6 | 3.5"),
        new("NoLabel", [new("Day", Raw, "3.5", Units: null)], "Day  5.5-7 6-6 | 3.5"),
        new("AMmolLabelOnAnotherStore",
            [new("Day", Raw, "3.5"), new("Night", Raw, "3.5", Units: "mmol/L")],
            "Day mg/dL 5.5-7 6-6 | 3.5; Night mmol/L 5.5-7 6-6 | 3.5"),
        new("Deleted", [new("Day", Raw, "3.5", Deleted: true)], "Day mg/dL 5.5-7 6-6 | 3.5"),
        new("DeletedSettings", [new("Day", Raw, "3.5", SettingsDeleted: true)], "Day mg/dL 5.5-7 6-6 | 3.5"),
        new("DeletedSchedules", [new("Day", Raw, "3.5", SchedulesDeleted: true)], "Day mg/dL 5.5-7 6-6 | 3.5"),
        new("AnotherConnector",
            [new("Other", Raw, "3.5", Source: "tconnectsync-connector"), new("Day", "100-120", "50", Document: "glooko_2")],
            "Other mg/dL 5.5-7 6-6 | 3.5; Day mg/dL 100-120 | 50"),

        new("ACopy", [new("Day", Raw, "3.5"), Copied(Raw, "3.5")],
            "Day mmol/L 99-126 108-108 | 63; Mine mg/dL 99-126 108-108 | 63"),
        new("ACopyOfADeletedProfile", [new("Day", Raw, "3.5", Deleted: true), Copied(Raw, "3.5")],
            "Day mg/dL 5.5-7 6-6 | 3.5; Mine mg/dL 5.5-7 6-6 | 3.5"),
        new("ACopyOfAProfileASyncCorrected", [new("Day", "99-126", "63", Units: "mmol/L"), Copied("5.5-7", "3.5")],
            "Day mmol/L 99-126 | 63; Mine mg/dL 99-126 | 63"),
        new("ACopyWithATypedSensitivity", [new("Day", Raw, "3.5"), Copied(Raw, "20")],
            "Day mmol/L 99-126 108-108 | 63; Mine mg/dL 5.5-7 6-6 | 20"),
        new("ACopyWithATypedTarget", [new("Day", Raw, "3.5"), Copied("5.5-7", "3.5"), Copied("99-126", "3.5", "copy_2")],
            "Day mmol/L 99-126 108-108 | 63; Mine mg/dL 5.5-7 | 3.5; Mine mg/dL 99-126 | 3.5"),
        new("ACopyWithASensitivityTypedInMgdl", [new("Day", Raw, "3.5"), Copied(Raw, "54")],
            "Day mmol/L 99-126 108-108 | 63; Mine mg/dL 99-126 108-108 | 54"),
        new("ACopyThatAPersonThenCorrected", [new("Day", Raw, "3.5"), Copied(Raw, "3.5"), Copied("100-120", "65", "copy_2")],
            "Day mmol/L 99-126 108-108 | 63; Mine mg/dL 99-126 108-108 | 63; Mine mg/dL 100-120 | 65"),
        new("ACopyOfACorrectedSensitivity", [new("Day", Raw, "20", IsfProperties: Corrected), Copied(Raw, "20")],
            "Day mg/dL 99-126 108-108 | 20; Mine mg/dL 5.5-7 6-6 | 20"),
        new("ACopyOfASensitivityItsOwnerSaysIsMgdl", [new("Day", Raw, "20", SettingsProperties: IsfIsMgdl), Copied(Raw, "20")],
            "Day mg/dL 5.5-7 6-6 | 20; Mine mg/dL 5.5-7 6-6 | 20"),
        new("ACopyOfAMgdlSensitivity",
            [new("Day", Raw, "3.5"), new("Day", "100-120", "20", Document: "glooko_2"), Copied(Raw, "20")],
            "Day mmol/L 99-126 108-108 | 63; Day mg/dL 100-120 | 20; Mine mg/dL 5.5-7 6-6 | 20"),
        new("ACopyWhoseConvertedSensitivityIsAMgdlOne", [new("Day", "100-120", "360"), Copied(Raw, "20")],
            "Day mg/dL 100-120 | 360; Mine mg/dL 5.5-7 6-6 | 20"),
        new("ACopyBesideAnotherOfItsCorrelation",
            [new("Day", Raw, "3.5"), Copied(Raw, null), Copied(null, "3.5", name: "Other")],
            "Day mmol/L 99-126 108-108 | 63; Mine mg/dL 99-126 108-108 | ; Other mg/dL  | 3.5"),
        new("AnEnteredProfileOfATenantWithoutGlooko", [Copied(Raw, "3.5")], "Mine mg/dL 5.5-7 6-6 | 3.5"),
        new("AnEnteredTargetOfATenantWithoutGlooko", [Copied(Raw, null)], "Mine mg/dL 5.5-7 6-6 | "),
    ];

    /// <summary>Gives the rows their ids, which <see cref="RowsOfAsync"/> orders them by.</summary>
    private static long _rows;

    internal static readonly Guid LongTenant = new("00000000-0000-7000-8000-000000000001");

    internal string Migrator { get; private set; } = string.Empty;
    internal Dictionary<string, List<JsonObject>> Before { get; private set; } = [];
    internal Dictionary<string, List<JsonObject>> AfterUp { get; private set; } = [];
    internal Dictionary<string, List<JsonObject>> AfterSecondRun { get; private set; } = [];
    internal Dictionary<string, List<JsonObject>> AfterDown { get; private set; } = [];
    internal Dictionary<string, List<JsonObject>> AfterUpAgain { get; private set; } = [];
    internal long LongTenantLeft { get; private set; }

    public async Task InitializeAsync()
    {
        Migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "convert_glooko_mmol")).MigratorConnectionString;
        await using (var conn = await NpgsqlTestCommands.OpenAsync(Migrator))
        {
            foreach (var table in Tables)
                await conn.ExecuteAsync($"ALTER TABLE {table} SET (autovacuum_enabled = false)");
            foreach (var @case in Cases)
                await SeedAsync(conn, @case.Tenant, @case.Stores);
            // The planner then expects the long tenant to hold as little as the others.
            foreach (var table in Tables)
                await conn.ExecuteAsync($"ANALYZE {table}");
            await SeedLongTenantAsync(conn);
        }

        Before = await RowsAsync();
        await MigrateToAsync(Migration);
        AfterUp = await RowsAsync();
        LongTenantLeft = (await NpgsqlTestCommands.QueryAsTenantAsync(
            Migrator, LongTenant, $"SELECT count(*) FROM sensitivity_schedules WHERE tenant_id = '{LongTenant}' AND (entries_json->0->>'Value')::numeric < 22.2", r => r.GetInt64(0))).Single();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, ConvertGlookoMmolProfiles.ConvertSql);
        AfterSecondRun = await RowsAsync();
        await MigrateToAsync(Previous);
        AfterDown = await RowsAsync();
        await MigrateToAsync(Migration);
        AfterUpAgain = await RowsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    internal static string Target(string blocks) => Schedule(blocks, block =>
    {
        var parts = block.Split('-');
        return $"\"Low\":{parts[0]},\"High\":{parts[1]}";
    });

    internal static string Isf(string blocks) => Schedule(blocks, block => $"\"Value\":{block}");

    private static string Schedule(string blocks, Func<string, string> fields) =>
        "[" + string.Join(",", blocks.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((block, i) =>
            $$"""{"Time":"{{i:00}}:00",{{fields(block)}},"TimeAsSeconds":{{i * 3600}}}""")) + "]";

    internal static async Task SeedAsync(NpgsqlConnection conn, Guid tenant, params Store[] stores)
    {
        await conn.SeedTenantAsync(tenant, $"glooko-{tenant:N}", "Glooko");
        await conn.PinTenantAsync(tenant);
        var correlations = new Dictionary<string, Guid>();
        foreach (var store in stores)
        {
            var copied = store.Source == "manual";
            if (!correlations.TryGetValue(store.Document, out var correlation))
                correlations[store.Document] = correlation = Guid.CreateVersion7();
            await InsertAsync("therapy_settings", "units, dia, delay, is_default, is_externally_managed", $"{Text(store.Units)}, 4, 0, false, {!copied}",
                store.SettingsProperties, store.Deleted || store.SettingsDeleted);
            if ((store.TargetJson ?? (store.Target is { } blocks ? Target(blocks) : null)) is { } target)
            {
                var id = await InsertAsync("target_range_schedules", "entries_json", $"'{target}'", store.TargetProperties, store.Deleted || store.SchedulesDeleted);
                if (store.TypedTarget is { } typed)
                    await EditAsync("TargetRangeSchedule", id, Target(typed));
            }

            if (store.Isf is { } isf)
            {
                var id = await InsertAsync("sensitivity_schedules", "entries_json", $"'{Isf(isf)}'", store.IsfProperties, store.Deleted || store.SchedulesDeleted);
                if (store.IsfChanged)
                    await conn.ExecuteAsync($"UPDATE sensitivity_schedules SET sys_updated_at = '{Written.AddDays(1):O}' WHERE id = '{id}'");
                if (store.TypedIsf is { } typed)
                    await EditAsync("SensitivitySchedule", id, Isf(typed));
            }

            async Task<Guid> InsertAsync(string table, string columns, string values, string? properties, bool deleted)
            {
                var id = new Guid($"00000000-0000-7000-8000-{Interlocked.Increment(ref _rows):x12}");
                await conn.ExecuteAsync($"""
                    INSERT INTO {table} (id, tenant_id, timestamp, profile_name, legacy_id, correlation_id, data_source,
                        additional_properties, deleted_at, deleted_by_user, sys_created_at, sys_updated_at, {columns})
                    VALUES ('{id}', '{tenant}', '{Written:O}', '{store.Name}', {Text(copied ? null : $"{store.Document}:{store.Name}")},
                        '{correlation}', '{store.Source}', {Text(properties)}, {Text(deleted ? Written.ToString("O") : null)}, false,
                        '{Written:O}', '{Written:O}', {values})
                    """);
                return id;
            }
        }

        Task EditAsync(string kind, Guid id, string typed) => conn.ExecuteAsync($"""
            INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, action, changes, created_at)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{kind}', '{id}', 'update',
                '{JsonSerializer.Serialize(new { EntriesJson = new { old = "[]", @new = typed } })}', '{Written:O}')
            """);

        static string Text(string? value) => value is null ? "NULL" : $"'{value}'";
    }

    /// <summary>Documents and copies of them, each pair with a sensitivity of its own.</summary>
    private static async Task SeedLongTenantAsync(NpgsqlConnection conn)
    {
        await SeedAsync(conn, LongTenant, new Store("Day", Raw, "3.5"), Copied(Raw, "3.5"));
        foreach (var table in Tables)
            await conn.ExecuteAsync($"""
                INSERT INTO {table}
                SELECT copy.*
                FROM {table} r
                CROSS JOIN generate_series(2, {Many}) n
                CROSS JOIN LATERAL jsonb_populate_record(r, jsonb_build_object(
                    'id', gen_random_uuid(), 'correlation_id', md5(r.correlation_id::text || n),
                    'legacy_id', CASE WHEN r.legacy_id IS NOT NULL THEN 'glooko_' || n || ':Day' END)
                    {(table == "sensitivity_schedules"
                        ? """|| jsonb_build_object('entries_json', jsonb_build_array(jsonb_build_object('Time', '00:00', 'TimeAsSeconds', 0, 'Value', 2 + n / 1000.0)))"""
                        : "")}) copy
                WHERE r.tenant_id = '{LongTenant}'
                """);
    }

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(Migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task<Dictionary<string, List<JsonObject>>> RowsAsync()
    {
        var rows = new Dictionary<string, List<JsonObject>>();
        foreach (var @case in Cases)
            rows[@case.Name] = await RowsOfAsync(Migrator, @case.Tenant);
        return rows;
    }

    /// <summary>The three kinds of rows of a tenant, each with its <c>table</c>, in the order they were seeded.</summary>
    internal static async Task<List<JsonObject>> RowsOfAsync(string connectionString, Guid tenant) =>
        await NpgsqlTestCommands.QueryAsTenantAsync(connectionString, tenant,
            string.Join(" UNION ALL ", Tables.Select(table =>
                $"SELECT (to_jsonb(r) || jsonb_build_object('table', '{table}'))::text, r.id FROM {table} r WHERE r.tenant_id = '{tenant}'")) + " ORDER BY 2",
            r => JsonNode.Parse(r.GetString(0))!.AsObject());

    /// <summary>The stores as the cases write them: name, label, targets and sensitivities.</summary>
    internal static string Describe(IEnumerable<JsonObject> rows) => string.Join("; ", rows
        .GroupBy(row => $"{row["legacy_id"]} {row["correlation_id"]} {row["profile_name"]}")
        .Select(store =>
        {
            var name = (string)store.First()["profile_name"]!;
            var units = (string?)store.Single(row => (string)row["table"]! == "therapy_settings")["units"];
            return $"{name} {units} {Blocks("target_range_schedules", "Low", "High")} | {Blocks("sensitivity_schedules", "Value")}";

            string Blocks(string table, params string[] fields) => string.Join(" ",
                (store.SingleOrDefault(row => (string)row["table"]! == table)?["entries_json"]?.AsArray() ?? [])
                .Select(entry => string.Join("-", fields.Select(field => Convert.ToString(entry![field]!.ToString(), CultureInfo.InvariantCulture)))));
        }));
}

[Trait("Category", "Integration")]
public class ConvertGlookoMmolProfilesTests(ConvertGlookoMmolProfilesFixture fixture) : IClassFixture<ConvertGlookoMmolProfilesFixture>
{
    public static TheoryData<string> Names() => [.. ConvertGlookoMmolProfilesFixture.Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(Names))]
    public void ConvertsWhatIsProvenAndLeavesTheRest(string name) =>
        ConvertGlookoMmolProfilesFixture.Describe(fixture.AfterUp[name])
            .Should().Be(ConvertGlookoMmolProfilesFixture.Cases.Single(c => c.Name == name).Expected);

    [Theory]
    [MemberData(nameof(Names))]
    public void WritesOnlyTheValuesTheLabelAndTheChangeStamp(string name)
    {
        foreach (var (before, after) in fixture.Before[name].Zip(fixture.AfterUp[name]))
        {
            var changed = before.Where(column => !JsonNode.DeepEquals(column.Value, after[column.Key])).Select(column => column.Key).ToList();
            if (changed.Count > 0)
                changed.Should().BeEquivalentTo((string)before["table"]! == "therapy_settings" ? "units" : "entries_json", "sys_updated_at");
        }
    }

    [Fact]
    public void KeepsTheTimesOfTheBlocks()
    {
        var before = fixture.Before["AWholeDocument"].Single(row => (string)row["table"]! == "target_range_schedules");
        var after = fixture.AfterUp["AWholeDocument"].Single(row => (string)row["table"]! == "target_range_schedules");

        after["entries_json"]!.AsArray().Select(e => (string)e!["Time"]! + e["TimeAsSeconds"]).Should()
            .Equal(before["entries_json"]!.AsArray().Select(e => (string)e!["Time"]! + e["TimeAsSeconds"]));
    }

    [Fact]
    public void RunningItAgainChangesNothing()
    {
        foreach (var (name, rows) in fixture.AfterUp)
            Json(fixture.AfterSecondRun[name]).Should().Be(Json(rows), name);
    }

    [Fact]
    public void DownPutsEveryOldValueBack_AndUpConvertsItAgain()
    {
        foreach (var (name, rows) in fixture.Before)
        {
            Json(fixture.AfterDown[name], stamps: false).Should().Be(Json(rows, stamps: false), name);
            Json(fixture.AfterUpAgain[name], stamps: false).Should().Be(Json(fixture.AfterUp[name], stamps: false), name);
        }

        ChangeStamps(fixture.AfterDown["AWholeDocument"]).Should().NotIntersectWith(ChangeStamps(fixture.AfterUp["AWholeDocument"]));
    }

    [Fact]
    public void ConvertsALongTenantWithinTheCommandTimeout() => fixture.LongTenantLeft.Should().Be(0);

    [Fact]
    public async Task DownLeavesSettingsWithAValueWrittenSince()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await NpgsqlTestCommands.ExecuteAsync(fixture.Migrator, ConvertGlookoMmolProfiles.ConvertSql);
        await WriteTargetAsync(tenant, "100-120");

        await NpgsqlTestCommands.ExecuteAsync(fixture.Migrator, ConvertGlookoMmolProfiles.UndoSql);

        (await StoresAsync(tenant)).Should().Be("Day mmol/L 100-120 | 63");
    }

    [Theory]
    [InlineData("6.5-8", "Day mmol/L 117-144 | 63")]
    [InlineData("100-120", "Day mg/dL 100-120 | 3.5")]
    public async Task AWriteThatIsRunning_EndsFirst_AndItsValuesAreTheOnesJudged(string written, string expected)
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await using var writer = await NpgsqlTestCommands.OpenAsync(fixture.Migrator);
        await writer.PinTenantAsync(tenant);
        await using var write = await writer.BeginTransactionAsync();
        await writer.ExecuteAsync(WriteTarget(tenant, written));

        var converting = NpgsqlTestCommands.ExecuteAsync(fixture.Migrator, ConvertGlookoMmolProfiles.ConvertSql);
        await PostgresLockWaits.UntilBlockedAsync(fixture.Migrator, converting);
        await write.CommitAsync();
        await converting;

        (await StoresAsync(tenant)).Should().Be(expected);
    }

    [Fact]
    public async Task AnImportOfAnOlderBuildThatWritesAfterwards_LeavesTheWrongValues_AndAnotherRunConvertsThem()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await NpgsqlTestCommands.ExecuteAsync(fixture.Migrator, ConvertGlookoMmolProfiles.ConvertSql);
        await NpgsqlTestCommands.ExecuteAsTenantAsync(fixture.Migrator, tenant, $"""
            {WriteTarget(tenant, "5.5-7")};
            UPDATE sensitivity_schedules SET entries_json = '{ConvertGlookoMmolProfilesFixture.Isf("3.5")}' WHERE tenant_id = '{tenant}';
            UPDATE therapy_settings SET units = 'mg/dL' WHERE tenant_id = '{tenant}';
            """);
        (await StoresAsync(tenant)).Should().Be("Day mg/dL 5.5-7 | 3.5");

        await NpgsqlTestCommands.ExecuteAsync(fixture.Migrator, ConvertGlookoMmolProfiles.ConvertSql);

        (await StoresAsync(tenant)).Should().Be("Day mmol/L 99-126 | 63");
    }

    private async Task SeedAsync(Guid tenant)
    {
        await using var conn = await NpgsqlTestCommands.OpenAsync(fixture.Migrator);
        await ConvertGlookoMmolProfilesFixture.SeedAsync(conn, tenant, new ConvertGlookoMmolProfilesFixture.Store("Day", "5.5-7", "3.5"));
    }

    private static string WriteTarget(Guid tenant, string blocks) =>
        $"UPDATE target_range_schedules SET entries_json = '{ConvertGlookoMmolProfilesFixture.Target(blocks)}' WHERE tenant_id = '{tenant}'";

    private Task WriteTargetAsync(Guid tenant, string blocks) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(fixture.Migrator, tenant, WriteTarget(tenant, blocks));

    private async Task<string> StoresAsync(Guid tenant) =>
        ConvertGlookoMmolProfilesFixture.Describe(await ConvertGlookoMmolProfilesFixture.RowsOfAsync(fixture.Migrator, tenant));

    private static IEnumerable<string> ChangeStamps(IEnumerable<JsonObject> rows) => rows.Select(row => (string)row["sys_updated_at"]!);

    private static string Json(IEnumerable<JsonObject> rows, bool stamps = true) => string.Join("\n", rows.Select(row =>
    {
        var copy = row.DeepClone().AsObject();
        if (!stamps)
            copy.Remove("sys_updated_at");
        return copy.ToJsonString();
    }));
}
