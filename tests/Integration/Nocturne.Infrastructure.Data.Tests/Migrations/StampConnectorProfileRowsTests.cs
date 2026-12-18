using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>StampConnectorProfileRows</c> on a real PostgreSQL as the migrator, over two tenants holding the
/// settings and schedule rows of every shape a connector, an uploader and an import leave.
/// </summary>
public class StampConnectorProfileRowsFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261217135858_AddRelaySignInBindings";
    private const string Migration = "20261218012241_StampConnectorProfileRows";

    internal static readonly string[] ScheduleTables =
        ["basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules"];

    internal static readonly Guid First = Guid.Parse("d1111111-1111-7111-8111-111111116015");
    internal static readonly Guid Second = Guid.Parse("d2222222-2222-7222-8222-222222226015");
    internal static readonly Guid Empty = Guid.Parse("d3333333-3333-7333-8333-333333336015");

    private static readonly DateTime Written = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private string _migrator = string.Empty;
    private readonly Dictionary<string, Guid> _tenantOf = [];

    internal Dictionary<(string Label, string Table), RowState> Before { get; private set; } = [];
    internal Dictionary<(string Label, string Table), RowState> AfterUp { get; private set; } = [];
    internal Dictionary<(string Label, string Table), RowState> AfterSecondRun { get; private set; } = [];

    internal static IEnumerable<string> Tables => ["therapy_settings", .. ScheduleTables];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "stamp_connector_profile_rows");
        _migrator = database.MigratorConnectionString;

        await NpgsqlTestCommands.SeedTenantAsync(_migrator, First);
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Second);
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Empty);

        await SeedAsync(First, "mylife", external: true, enteredBy: "MyLife", device: "MyLife");
        await SeedAsync(First, "glooko", external: true, enteredBy: "Glooko", device: "Glooko");
        await SeedAsync(First, "mylife-deleted", external: true, enteredBy: "MyLife", device: "MyLife", deleted: true);
        await SeedAsync(First, "glooko-deleted", external: true, enteredBy: "Glooko", device: "Glooko", deleted: true);
        await SeedAsync(First, "glooko-uploader", external: false, enteredBy: "Glooko", device: "Glooko");
        await SeedAsync(First, "glooko-other-device", external: true, enteredBy: "Glooko", device: "pump");
        await SeedAsync(First, "glooko-no-legacy-id", external: true, enteredBy: "Glooko", device: "Glooko", legacyId: false);
        await SeedAsync(First, "tandem", external: true, enteredBy: "Tandem", device: "Tandem");
        await SeedAsync(First, "nightscout-import", external: false, enteredBy: "Loop", device: "Loop");
        await SeedAsync(First, "already-sourced", external: true, enteredBy: "Glooko", device: "Glooko", dataSource: "aaps");
        await SeedAsync(First, "stamped-settings-only", external: true, enteredBy: "Glooko", device: "Glooko",
            dataSource: "glooko-connector", schedulesDataSource: null);
        await SeedSettingsAsync(First, "sourced-settings-null-schedules", true, "Glooko", "Glooko", false, "aaps",
            "sourced-settings-null-schedules-legacy");
        foreach (var table in ScheduleTables)
            await SeedScheduleAsync(First, "sourced-settings-null-schedules", table, "sourced-settings-null-schedules-legacy", null, false);
        await SeedAsync(Second, "second-mylife", external: true, enteredBy: "MyLife", device: "MyLife");
        await SeedAsync(Second, "second-uploader", external: false, enteredBy: "MyLife", device: "MyLife");
        await SeedAsync(Empty, "empty-tenant-uploader", external: false, enteredBy: "Glooko", device: "Glooko");
        await SeedSettingsOnlyAsync(Second, "settings-without-schedules", enteredBy: "Glooko");
        await SeedScheduleOnlyAsync(Second, "schedule-without-settings", "mylife-legacy");

        Before = await StateAsync();

        await MigrateToAsync(Migration);
        AfterUp = await StateAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, StampConnectorProfileRows.StampSql);
        AfterSecondRun = await StateAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string Quoted(string? value) => value is null ? "NULL" : $"'{value.Replace("'", "''")}'";

    private async Task SeedAsync(
        Guid tenant, string label, bool external, string enteredBy, string device, bool deleted = false,
        string? dataSource = null, bool legacyId = true,
        string? schedulesDataSource = null)
    {
        await SeedSettingsAsync(tenant, label, external, enteredBy, device, deleted, dataSource,
            legacyId ? $"{label}-legacy" : null);
        foreach (var table in ScheduleTables)
        {
            await SeedScheduleAsync(tenant, label, table, $"{label}-legacy",
                schedulesDataSource ?? (dataSource == "aaps" ? dataSource : null), deleted);
        }
    }

    private async Task SeedSettingsOnlyAsync(Guid tenant, string label, string enteredBy) =>
        await SeedSettingsAsync(tenant, label, true, enteredBy, enteredBy, false, null, $"{label}-legacy");

    private async Task SeedScheduleOnlyAsync(Guid tenant, string label, string legacyId)
    {
        foreach (var table in ScheduleTables)
            await SeedScheduleAsync(tenant, label, table, legacyId, null, false);
    }

    private async Task SeedSettingsAsync(
        Guid tenant, string label, bool external, string enteredBy, string device, bool deleted,
        string? dataSource, string? legacyId)
    {
        _tenantOf[label] = tenant;
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO therapy_settings (
                id, tenant_id, timestamp, profile_name, units, dia, carbs_hr, delay, per_gi_values, is_default,
                is_externally_managed, data_source, legacy_id, device, entered_by, deleted_at,
                sys_created_at, sys_updated_at)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{Written:O}', '{label}', 'mg/dl', 0, 20, 20, false, false,
                {(external ? "true" : "false")}, {Quoted(dataSource)}, {Quoted(legacyId)}, {Quoted(device)}, {Quoted(enteredBy)},
                {(deleted ? $"'{Written:O}'" : "NULL")}, '{Written:O}', '{Written:O}');
            """);
    }

    private async Task SeedScheduleAsync(
        Guid tenant, string label, string table, string legacyId, string? dataSource, bool deleted)
    {
        _tenantOf[label] = tenant;
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO {table} (id, tenant_id, timestamp, profile_name, entries_json, data_source, legacy_id, deleted_at,
                sys_created_at, sys_updated_at)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{Written:O}', '{label}', '[]'::jsonb, {Quoted(dataSource)},
                {Quoted(legacyId)}, {(deleted ? $"'{Written:O}'" : "NULL")}, '{Written:O}', '{Written:O}');
            """);
    }

    private async Task<Dictionary<(string, string), RowState>> StateAsync()
    {
        var rows = new Dictionary<(string, string), RowState>();
        foreach (var (label, tenant) in _tenantOf)
        {
            foreach (var table in Tables)
            {
                var found = await NpgsqlTestCommands.QueryAsTenantAsync(_migrator, tenant,
                    $"SELECT data_source, sys_updated_at, deleted_at FROM {table} WHERE profile_name = '{label}' AND tenant_id = '{tenant}'",
                    r => new RowState(
                        r.IsDBNull(0) ? null : r.GetString(0), r.GetFieldValue<DateTime>(1), !r.IsDBNull(2)));
                if (found.Count > 0)
                    rows[(label, table)] = found.Single();
            }
        }

        return rows;
    }

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

internal sealed record RowState(string? DataSource, DateTime SysUpdatedAt, bool Deleted);

[Trait("Category", "Integration")]
public class StampConnectorProfileRowsTests(StampConnectorProfileRowsFixture fixture)
    : IClassFixture<StampConnectorProfileRowsFixture>
{
    public static TheoryData<string, string, string> Stamped()
    {
        var data = new TheoryData<string, string, string>();
        var expected = new[]
        {
            ("mylife", "mylife-connector"),
            ("glooko", "glooko-connector"),
            ("mylife-deleted", "mylife-connector"),
            ("glooko-deleted", "glooko-connector"),
            ("second-mylife", "mylife-connector"),
        };
        foreach (var (label, source) in expected)
            foreach (var table in StampConnectorProfileRowsFixture.Tables)
                data.Add(label, table, source);
        data.Add("settings-without-schedules", "therapy_settings", "glooko-connector");
        return data;
    }

    public static TheoryData<string, string> Untouched()
    {
        var data = new TheoryData<string, string>();
        foreach (var label in new[]
        {
            "glooko-uploader", "glooko-other-device", "glooko-no-legacy-id", "tandem", "nightscout-import",
            "already-sourced", "sourced-settings-null-schedules", "second-uploader", "empty-tenant-uploader",
            "schedule-without-settings",
        })
            foreach (var table in StampConnectorProfileRowsFixture.Tables)
                data.Add(label, table);
        return data;
    }

    [Theory]
    [MemberData(nameof(Stamped))]
    public void Up_fills_the_source_of_a_connector_row_in_every_table(string label, string table, string source)
    {
        fixture.Before[(label, table)].DataSource.Should().BeNull();

        fixture.AfterUp[(label, table)].DataSource.Should().Be(source);
    }

    [Theory]
    [MemberData(nameof(Stamped))]
    public void Up_leaves_a_stamped_row_where_it_was_and_unsent(string label, string table, string source)
    {
        _ = source;

        fixture.AfterUp[(label, table)].SysUpdatedAt.Should().Be(fixture.Before[(label, table)].SysUpdatedAt);
        fixture.AfterUp[(label, table)].Deleted.Should().Be(fixture.Before[(label, table)].Deleted);
    }

    [Theory]
    [MemberData(nameof(Untouched))]
    public void Up_leaves_every_other_row_as_it_was(string label, string table)
    {
        fixture.Before.ContainsKey((label, table)).Should().Be(
            !(label is "schedule-without-settings" && table == "therapy_settings"));
        if (fixture.Before.TryGetValue((label, table), out var before))
            fixture.AfterUp[(label, table)].Should().Be(before);
    }

    [Fact]
    public void Up_fills_the_schedules_of_a_settings_row_it_stamped_in_an_earlier_run()
    {
        fixture.AfterUp[("stamped-settings-only", "therapy_settings")].DataSource.Should().Be("glooko-connector");
        foreach (var table in StampConnectorProfileRowsFixture.ScheduleTables)
            fixture.AfterUp[("stamped-settings-only", table)].DataSource.Should().Be("glooko-connector");
    }

    [Fact]
    public void Running_the_stamp_again_changes_nothing()
    {
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);
    }
}
