using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>ClearInventedDiaFromTherapySettings</c> on a real PostgreSQL as the migrator, over two tenants
/// holding therapy settings of every source with a DIA of 3, written before and after the cutoff, and the
/// profile switch snapshots that copied them.
/// </summary>
public class ClearInventedDiaFromTherapySettingsFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261216120216_DropChatLinkIsActive";
    private const string Migration = "20261216211034_ClearInventedDiaFromTherapySettings";

    internal static readonly Guid First = Guid.Parse("d1111111-1111-7111-8111-111111115396");
    internal static readonly Guid Second = Guid.Parse("d2222222-2222-7222-8222-222222225396");

    private static readonly DateTime Before = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime After = new(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Cutoff = new(2026, 12, 3, 5, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Effective = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Switched = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);

    private string _migrator = string.Empty;
    private readonly Dictionary<string, (Guid Tenant, Guid Id)> _settings = [];
    private readonly Dictionary<string, (Guid Tenant, Guid Id)> _snapshots = [];

    internal Dictionary<string, SettingsRow> SettingsBefore { get; private set; } = [];
    internal Dictionary<string, SettingsRow> SettingsAfterUp { get; private set; } = [];
    internal Dictionary<string, SettingsRow> SettingsAfterSecondRun { get; private set; } = [];
    internal Dictionary<string, SnapshotRow> SnapshotsBefore { get; private set; } = [];
    internal Dictionary<string, SnapshotRow> SnapshotsAfterUp { get; private set; } = [];
    internal Dictionary<string, SnapshotRow> SnapshotsAfterSecondRun { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "clear_invented_dia_settings");
        _migrator = database.MigratorConnectionString;

        await NpgsqlTestCommands.SeedTenantAsync(_migrator, First);
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Second);

        await SeedConnectorAsync(First, "mylife-before", "MyLife");
        await SeedConnectorAsync(First, "mylife-after", "MyLife", created: After);
        await SeedConnectorAsync(First, "mylife-other-dia", "MyLife", dia: 4);
        await SeedConnectorAsync(First, "mylife-already-zero", "MyLife", dia: 0);
        await SeedConnectorAsync(First, "glooko-before", "Glooko");
        await SeedConnectorAsync(First, "glooko-other-dia", "Glooko", dia: 4.5);
        await SeedSettingsAsync(First, "guided", "manual", correlation: Guid.CreateVersion7());
        await SeedSettingsAsync(First, "guided-after", "manual", correlation: Guid.CreateVersion7(), created: After);
        await SeedSettingsAsync(First, "guided-other-field-edited", "manual", correlation: Guid.CreateVersion7(),
            audit: """{"Units": {"old": "mg/dl", "new": "mmol/L"}}""");
        await SeedSettingsAsync(First, "guided-dia-edited", "manual", correlation: Guid.CreateVersion7(),
            audit: """{"Dia": {"old": 0, "new": 3}}""");
        await SeedSettingsAsync(First, "guided-other-dia", "manual", correlation: Guid.CreateVersion7(), dia: 5);
        await SeedSettingsAsync(First, "manual-with-device", "manual", correlation: Guid.CreateVersion7(), device: "pump");
        await SeedSettingsAsync(First, "manual-uploaded", "manual", legacyId: "abc123");
        await SeedSettingsAsync(First, "manual-with-legacy-id", "manual", correlation: Guid.CreateVersion7(), legacyId: "ghi789");
        await SeedConnectorAsync(First, "mylife-at-cutoff", "MyLife", created: Cutoff);
        await SeedSettingsAsync(First, "aaps-upload", "aaps", legacyId: "def456");
        await SeedSettingsAsync(First, "uploaded-no-source", null, correlation: Guid.CreateVersion7());
        await SeedSettingsAsync(First, "connector-not-external", null, legacyId: "x-1", enteredBy: "MyLife", device: "MyLife");
        await SeedSettingsAsync(First, "connector-other-entered-by", null, external: true, legacyId: "x-2", enteredBy: "Tandem", device: "Tandem");
        await SeedSettingsAsync(First, "connector-no-legacy-id", null, external: true, enteredBy: "MyLife", device: "MyLife");
        await SeedSettingsAsync(First, "connector-other-device", null, external: true, legacyId: "x-3", enteredBy: "MyLife", device: "pump");
        await SeedSettingsAsync(First, "manual-no-correlation", "manual");
        await SeedSettingsAsync(First, "manual-with-app", "manual", correlation: Guid.CreateVersion7(), app: "setup-app");
        await SeedSettingsAsync(First, "manual-with-entered-by", "manual", correlation: Guid.CreateVersion7(), enteredBy: "someone");
        await SeedSettingsAsync(First, "manual-external", "manual", external: true, correlation: Guid.CreateVersion7());
        await SeedSettingsAsync(First, "guided-delete-audit", "manual", correlation: Guid.CreateVersion7(),
            audit: """{"Dia": {"old": 3, "new": null}}""", auditAction: "delete");
        await SeedSettingsAsync(First, "guided-other-entity-audit", "manual", correlation: Guid.CreateVersion7(),
            audit: """{"Dia": {"old": 0, "new": 3}}""", auditEntityType: "Profile");
        await SeedSettingsAsync(First, "nightscout-external", "nightscout-connector", external: true);
        await SeedConnectorAsync(Second, "other-tenant-mylife", "MyLife");
        await SeedSettingsAsync(Second, "other-tenant-guided", "manual", correlation: Guid.CreateVersion7());

        await SeedSwitchAsync(First, "switch-cleared", "mylife-before");
        await SeedSwitchAsync(First, "switch-customised", "glooko-before", customised: true);
        await SeedSwitchAsync(First, "switch-guided", "guided");
        await SeedSwitchAsync(First, "switch-kept-row", "aaps-upload");
        await SeedSwitchAsync(First, "switch-kept-by-audit", "guided-dia-edited");
        await SeedSwitchAsync(First, "switch-after-cutoff-row", "mylife-after");
        await SeedSwitchAsync(First, "switch-row-already-zero", "mylife-already-zero");
        await SeedSwitchAsync(First, "switch-other-snapshot-dia", "mylife-before", snapshotDia: "4");
        await SeedSwitchAsync(First, "switch-no-snapshot-dia", "mylife-before", snapshotDia: null);
        await SeedSwitchAsync(First, "switch-uploader", "mylife-before", origin: "Uploader");
        await SeedSwitchAsync(First, "switch-uploaded-legacy", "mylife-before", legacyId: "upload-1");
        await SeedSwitchAsync(First, "switch-other-source", "mylife-before", dataSource: "aaps");
        await SeedSwitchAsync(Second, "switch-other-tenant", "other-tenant-mylife");

        await SeedConnectorAsync(First, "stacked-cleared", "MyLife", profile: "stacked-a");
        await SeedSettingsAsync(First, "stacked-later-kept", "aaps", legacyId: "later-a", profile: "stacked-a", timestamp: Switched.AddDays(1));
        await SeedSettingsAsync(First, "stacked-earlier-kept", "aaps", legacyId: "earlier-b", profile: "stacked-b");
        await SeedConnectorAsync(First, "stacked-later-cleared", "MyLife", profile: "stacked-b", timestamp: Switched.AddDays(1));
        await SeedSwitchAsync(First, "switch-active-row-cleared", "stacked-cleared");
        await SeedSwitchAsync(First, "switch-active-row-kept", "stacked-earlier-kept");

        await SeedConnectorAsync(First, "deleted-after-switch", "MyLife", deletedAt: Switched.AddDays(1));
        await SeedSwitchAsync(First, "switch-row-deleted-after", "deleted-after-switch");
        await SeedSettingsAsync(First, "deleted-before-older-kept", "aaps", legacyId: "older-c", profile: "deleted-before");
        await SeedConnectorAsync(First, "deleted-before-switch", "MyLife", profile: "deleted-before",
            timestamp: Effective.AddDays(1), deletedAt: Switched.AddDays(-1));
        await SeedSwitchAsync(First, "switch-row-deleted-before", "deleted-before-switch");

        SettingsBefore = await SettingsAsync();
        SnapshotsBefore = await SnapshotsAsync();

        await MigrateToAsync(Migration);
        SettingsAfterUp = await SettingsAsync();
        SnapshotsAfterUp = await SnapshotsAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, ClearInventedDiaFromTherapySettings.RepairSql);
        SettingsAfterSecondRun = await SettingsAsync();
        SnapshotsAfterSecondRun = await SnapshotsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string Quoted(string? value) => value is null ? "NULL" : $"'{value.Replace("'", "''")}'";

    private Task SeedConnectorAsync(
        Guid tenant, string label, string connector, double dia = 3, DateTime? created = null,
        string? profile = null, DateTime? timestamp = null, DateTime? deletedAt = null)
        => SeedSettingsAsync(tenant, label, null, external: true, dia: dia, created: created,
            legacyId: $"{label}-legacy", enteredBy: connector, device: connector, profile: profile,
            timestamp: timestamp, deletedAt: deletedAt);

    private async Task SeedSettingsAsync(
        Guid tenant, string label, string? dataSource, bool external = false, double dia = 3,
        DateTime? created = null, Guid? correlation = null, string? legacyId = null, string? device = null,
        string? audit = null, string? profile = null, DateTime? timestamp = null, string? app = null,
        string? enteredBy = null, string auditAction = "update", string auditEntityType = "TherapySettings",
        DateTime? deletedAt = null)
    {
        var id = Guid.CreateVersion7();
        var written = created ?? Before;
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO therapy_settings (
                id, tenant_id, timestamp, profile_name, units, dia, carbs_hr, delay, per_gi_values, is_default,
                is_externally_managed, data_source, legacy_id, correlation_id, device, app, entered_by, deleted_at,
                sys_created_at, sys_updated_at)
            VALUES ('{id}', '{tenant}', '{timestamp ?? Effective:O}', '{profile ?? label}', 'mg/dl', {dia}, 20, 20, false, false,
                {(external ? "true" : "false")}, {Quoted(dataSource)}, {Quoted(legacyId)},
                {(correlation is { } c ? $"'{c}'" : "NULL")}, {Quoted(device)}, {Quoted(app)}, {Quoted(enteredBy)},
                {(deletedAt is { } d ? $"'{d:O}'" : "NULL")}, '{written:O}', '{written:O}');
            """);
        if (audit is not null)
        {
            await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
                INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, action, changes, created_at)
                VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{auditEntityType}', '{id}', '{auditAction}', '{audit}'::jsonb, '{After:O}');
                """);
        }

        _settings[label] = (tenant, id);
    }

    private async Task SeedSwitchAsync(
        Guid tenant, string label, string settingsLabel, bool customised = false, string? snapshotDia = "3",
        string origin = "User", string? legacyId = null, string dataSource = "manual")
    {
        var id = Guid.CreateVersion7();
        var profile = await NpgsqlTestCommands.QueryAsTenantAsync(_migrator, tenant,
            $"SELECT profile_name FROM therapy_settings WHERE id = '{_settings[settingsLabel].Id}'",
            r => r.GetString(0));
        var snapshot = $$"""{"Units": "mg/dl", "CarbsHr": 20{{(snapshotDia is null ? "" : $", \"Dia\": {snapshotDia}")}}, "Timezone": "UTC"}""";
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO profile_activations (
                id, tenant_id, start_timestamp, phase, origin, base_profile_name, percentage, timeshift_ms,
                snapshot, snapshot_is_customized, legacy_id, data_source, sys_created_at, sys_updated_at)
            VALUES ('{id}', '{tenant}', '{Switched:O}', 'Requested', '{origin}', '{profile.Single()}', 100, 0,
                '{snapshot}', {(customised ? "true" : "false")}, {Quoted(legacyId)}, '{dataSource}', '{Before:O}', '{Before:O}');
            """);
        _snapshots[label] = (tenant, id);
    }

    private async Task<Dictionary<string, SettingsRow>> SettingsAsync()
    {
        var rows = new Dictionary<string, SettingsRow>();
        foreach (var (label, (tenant, id)) in _settings)
        {
            var row = await NpgsqlTestCommands.QueryAsTenantAsync(_migrator, tenant,
                $"SELECT dia, sys_updated_at FROM therapy_settings WHERE id = '{id}'",
                r => new SettingsRow(r.GetDouble(0), r.GetFieldValue<DateTime>(1)));
            rows[label] = row.Single();
        }

        return rows;
    }

    private async Task<Dictionary<string, SnapshotRow>> SnapshotsAsync()
    {
        var rows = new Dictionary<string, SnapshotRow>();
        foreach (var (label, (tenant, id)) in _snapshots)
        {
            var row = await NpgsqlTestCommands.QueryAsTenantAsync(_migrator, tenant,
                $"SELECT snapshot::text, sys_updated_at FROM profile_activations WHERE id = '{id}'",
                r => new SnapshotRow(
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r.GetString(0))!
                        .ToDictionary(p => p.Key, p => p.Value.GetRawText()),
                    r.GetFieldValue<DateTime>(1)));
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

internal sealed record SettingsRow(double Dia, DateTime SysUpdatedAt);

internal sealed record SnapshotRow(Dictionary<string, string> Snapshot, DateTime SysUpdatedAt);

[Trait("Category", "Integration")]
public class ClearInventedDiaFromTherapySettingsTests(ClearInventedDiaFromTherapySettingsFixture fixture)
    : IClassFixture<ClearInventedDiaFromTherapySettingsFixture>
{
    [Theory]
    [InlineData("mylife-before")]
    [InlineData("glooko-before")]
    [InlineData("guided")]
    [InlineData("guided-other-field-edited")]
    [InlineData("other-tenant-mylife")]
    [InlineData("other-tenant-guided")]
    [InlineData("stacked-cleared")]
    [InlineData("stacked-later-cleared")]
    [InlineData("guided-delete-audit")]
    [InlineData("guided-other-entity-audit")]
    [InlineData("deleted-after-switch")]
    [InlineData("deleted-before-switch")]
    public void Up_clears_the_dia_of_a_source_where_the_three_is_certainly_invented(string label)
    {
        fixture.SettingsBefore[label].Dia.Should().Be(3);

        fixture.SettingsAfterUp[label].Dia.Should().Be(0);
        fixture.SettingsAfterUp[label].SysUpdatedAt.Should().BeAfter(fixture.SettingsBefore[label].SysUpdatedAt);
    }

    [Theory]
    [InlineData("mylife-after")]
    [InlineData("mylife-other-dia")]
    [InlineData("mylife-already-zero")]
    [InlineData("glooko-other-dia")]
    [InlineData("guided-after")]
    [InlineData("guided-dia-edited")]
    [InlineData("guided-other-dia")]
    [InlineData("manual-with-device")]
    [InlineData("manual-uploaded")]
    [InlineData("aaps-upload")]
    [InlineData("uploaded-no-source")]
    [InlineData("nightscout-external")]
    [InlineData("stacked-later-kept")]
    [InlineData("stacked-earlier-kept")]
    [InlineData("connector-not-external")]
    [InlineData("connector-other-entered-by")]
    [InlineData("connector-no-legacy-id")]
    [InlineData("connector-other-device")]
    [InlineData("manual-with-legacy-id")]
    [InlineData("mylife-at-cutoff")]
    [InlineData("manual-no-correlation")]
    [InlineData("manual-with-app")]
    [InlineData("manual-with-entered-by")]
    [InlineData("manual-external")]
    [InlineData("deleted-before-older-kept")]
    public void Up_leaves_every_other_settings_row_as_it_was(string label)
    {
        fixture.SettingsAfterUp[label].Should().Be(fixture.SettingsBefore[label]);
    }

    [Theory]
    [InlineData("switch-cleared")]
    [InlineData("switch-guided")]
    [InlineData("switch-other-tenant")]
    [InlineData("switch-active-row-cleared")]
    [InlineData("switch-row-deleted-after")]
    public void Up_removes_the_dia_from_a_native_snapshot_whose_active_row_it_cleared(string label)
    {
        fixture.SnapshotsBefore[label].Snapshot.Should().ContainKey("Dia");

        fixture.SnapshotsAfterUp[label].Snapshot.Should().NotContainKey("Dia");
        fixture.SnapshotsAfterUp[label].Snapshot.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["Units"] = "\"mg/dl\"", ["CarbsHr"] = "20", ["Timezone"] = "\"UTC\"" });
        fixture.SnapshotsAfterUp[label].SysUpdatedAt.Should().BeAfter(fixture.SnapshotsBefore[label].SysUpdatedAt);
    }

    [Theory]
    [InlineData("switch-customised")]
    [InlineData("switch-kept-row")]
    [InlineData("switch-kept-by-audit")]
    [InlineData("switch-after-cutoff-row")]
    [InlineData("switch-row-already-zero")]
    [InlineData("switch-other-snapshot-dia")]
    [InlineData("switch-no-snapshot-dia")]
    [InlineData("switch-uploader")]
    [InlineData("switch-uploaded-legacy")]
    [InlineData("switch-other-source")]
    [InlineData("switch-active-row-kept")]
    [InlineData("switch-row-deleted-before")]
    public void Up_leaves_every_other_snapshot_as_it_was(string label)
    {
        fixture.SnapshotsAfterUp[label].Should().BeEquivalentTo(fixture.SnapshotsBefore[label]);
    }

    [Fact]
    public void Running_the_repair_again_changes_nothing()
    {
        fixture.SettingsAfterSecondRun.Should().BeEquivalentTo(fixture.SettingsAfterUp);
        fixture.SnapshotsAfterSecondRun.Should().BeEquivalentTo(fixture.SnapshotsAfterUp);
    }
}
