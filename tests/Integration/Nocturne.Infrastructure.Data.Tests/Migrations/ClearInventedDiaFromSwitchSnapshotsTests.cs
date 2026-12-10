using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>ClearInventedDiaFromSwitchSnapshots</c> on a real PostgreSQL as the migrator, over two
/// tenants holding profile activations whose snapshots carry a DIA of 3, with and without a <c>dia</c>
/// that reads as a number (a JSON number or a numeric string) in the <c>profileJson</c> they were
/// uploaded with.
/// </summary>
public class ClearInventedDiaFromSwitchSnapshotsFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261209122108_AddExerciseAdjustmentNotExercise";
    private const string Migration = "20261209150002_ClearInventedDiaFromSwitchSnapshots";

    internal static readonly Guid First = Guid.Parse("d1111111-1111-7111-8111-111111115241");
    internal static readonly Guid Second = Guid.Parse("d2222222-2222-7222-8222-222222225241");

    private static readonly DateTime Written = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);

    private string _migrator = string.Empty;
    private readonly Dictionary<string, (Guid Tenant, Guid Id)> _rows = [];

    internal Dictionary<string, ActivationRow> Before { get; private set; } = [];
    internal Dictionary<string, ActivationRow> AfterUp { get; private set; } = [];
    internal Dictionary<string, ActivationRow> AfterSecondRun { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "clear_invented_dia");
        _migrator = database.MigratorConnectionString;

        await NpgsqlTestCommands.SeedTenantAsync(_migrator, First);
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Second);

        await SeedAsync(First, "no-dia", Snapshot("3"), Raw("""{"carbs_hr": 25}"""));
        await SeedAsync(First, "dia-null", Snapshot("3"), Raw("""{"dia": null}"""));
        await SeedAsync(First, "dia-blank", Snapshot("3"), Raw("""{"dia": ""}"""));
        await SeedAsync(First, "dia-text", Snapshot("3"), Raw("""{"dia": "abc"}"""));
        await SeedAsync(First, "dia-object", Snapshot("3"), Raw("""{"dia": {"a": 1}}"""));
        await SeedAsync(First, "dia-huge-exponent", Snapshot("3"), Raw("""{"dia": "1e200000"}"""));
        await SeedAsync(First, "dia-out-of-range", Snapshot("3"), Raw("""{"dia": 1e301}"""));
        await SeedAsync(First, "dia-tab-padded", Snapshot("3"), Raw("""{"dia": "\t3"}"""));
        await SeedAsync(First, "only-a-longer-key", Snapshot("3"), Raw("""{"dia_hours": 3}"""));
        await SeedAsync(First, "snapshot-dia-with-fraction", Snapshot("3.0"), Raw("""{"carbs_hr": 25}"""));
        await SeedAsync(First, "no-raw-json", Snapshot("3"), additionalProperties: """{"percentageOmitted": true}""");
        await SeedAsync(First, "no-residue", Snapshot("3"));
        await SeedAsync(First, "ended-and-deleted", Snapshot("3"), Raw("""{"carbs_hr": 25}"""), deleted: true);
        await SeedAsync(First, "dia-set-to-three", Snapshot("3"), Raw("""{"dia": 3}"""));
        await SeedAsync(First, "dia-fractional-three", Snapshot("3"), Raw("""{"dia": 3.0}"""));
        await SeedAsync(First, "dia-numeric-string", Snapshot("3"), Raw("""{"dia": "3"}"""));
        await SeedAsync(First, "dia-space-padded", Snapshot("3"), Raw("""{"dia": " 3 "}"""));
        await SeedAsync(First, "profile-json-not-json", Snapshot("3"), Raw("not json"));
        await SeedAsync(First, "another-dia", Snapshot("4"), Raw("""{"carbs_hr": 25}"""));
        await SeedAsync(First, "another-dia-no-raw-json", Snapshot("4"));
        await SeedAsync(First, "no-snapshot-dia", Snapshot(null), Raw("""{"carbs_hr": 25}"""));
        await SeedAsync(Second, "other-tenant-no-dia", Snapshot("3"), Raw("""{"carbs_hr": 25}"""));
        await SeedAsync(Second, "other-tenant-no-raw-json", Snapshot("3"));
        await SeedAsync(Second, "other-tenant-dia-set", Snapshot("3"), Raw("""{"dia": 3}"""));

        Before = await RowsAsync();

        await MigrateToAsync(Migration);
        AfterUp = await RowsAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, ClearInventedDiaFromSwitchSnapshots.RepairSql);
        AfterSecondRun = await RowsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string Snapshot(string? dia) =>
        $$"""{"Units": "mg/dl", "CarbsHr": 20{{(dia is null ? "" : $", \"Dia\": {dia}")}}, "Timezone": "UTC"}""";

    private static string Raw(string profileJson) =>
        $$"""{"profileJson": {{JsonSerializer.Serialize(profileJson)}}}""";

    private async Task SeedAsync(
        Guid tenant, string label, string snapshot, string? additionalProperties = null, bool deleted = false)
    {
        var id = Guid.CreateVersion7();
        var properties = additionalProperties is null ? "NULL" : $"'{additionalProperties.Replace("'", "''")}'";
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO profile_activations (
                id, tenant_id, start_timestamp, phase, origin, base_profile_name, percentage, timeshift_ms,
                snapshot, snapshot_is_customized, additional_properties, deleted_at, sys_created_at, sys_updated_at)
            VALUES ('{id}', '{tenant}', '{Written:O}', 'Requested', 'Uploader', 'Default', 100, 0,
                '{snapshot}', false, {properties}, {(deleted ? $"'{Written:O}'" : "NULL")}, '{Written:O}', '{Written:O}');
            """);
        _rows[label] = (tenant, id);
    }

    private async Task<Dictionary<string, ActivationRow>> RowsAsync()
    {
        var rows = new Dictionary<string, ActivationRow>();
        foreach (var (label, (tenant, id)) in _rows)
        {
            var row = await NpgsqlTestCommands.QueryAsTenantAsync(_migrator, tenant,
                $"SELECT snapshot::text, sys_updated_at FROM profile_activations WHERE id = '{id}'",
                r => new ActivationRow(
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

[Trait("Category", "Integration")]
public class ClearInventedDiaFromSwitchSnapshotsTests(ClearInventedDiaFromSwitchSnapshotsFixture fixture)
    : IClassFixture<ClearInventedDiaFromSwitchSnapshotsFixture>
{
    [Theory]
    [InlineData("no-dia")]
    [InlineData("dia-null")]
    [InlineData("dia-blank")]
    [InlineData("dia-text")]
    [InlineData("dia-object")]
    [InlineData("dia-huge-exponent")]
    [InlineData("dia-out-of-range")]
    [InlineData("dia-tab-padded")]
    [InlineData("only-a-longer-key")]
    [InlineData("snapshot-dia-with-fraction")]
    [InlineData("ended-and-deleted")]
    [InlineData("other-tenant-no-dia")]
    public void Up_removes_the_dia_where_the_uploaded_profile_set_none_in_every_tenant(string label)
    {
        fixture.Before[label].Snapshot.Should().ContainKey("Dia");

        fixture.AfterUp[label].Snapshot.Should().NotContainKey("Dia");
        fixture.AfterUp[label].Snapshot.Should().BeEquivalentTo(
            fixture.Before[label].Snapshot.Where(p => p.Key != "Dia").ToDictionary(p => p.Key, p => p.Value));
        fixture.AfterUp[label].SysUpdatedAt.Should().BeAfter(fixture.Before[label].SysUpdatedAt);
    }

    [Theory]
    [InlineData("dia-set-to-three")]
    [InlineData("dia-fractional-three")]
    [InlineData("dia-numeric-string")]
    [InlineData("dia-space-padded")]
    [InlineData("profile-json-not-json")]
    [InlineData("no-raw-json")]
    [InlineData("no-residue")]
    [InlineData("other-tenant-no-raw-json")]
    [InlineData("another-dia")]
    [InlineData("another-dia-no-raw-json")]
    [InlineData("no-snapshot-dia")]
    [InlineData("other-tenant-dia-set")]
    public void Up_leaves_every_other_activation_as_it_was(string label)
    {
        fixture.AfterUp[label].Should().BeEquivalentTo(fixture.Before[label]);
    }

    [Fact]
    public void Up_leaves_the_other_snapshot_keys_as_they_were()
    {
        fixture.AfterUp["no-dia"].Snapshot.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["Units"] = "\"mg/dl\"", ["CarbsHr"] = "20", ["Timezone"] = "\"UTC\"" });
    }

    [Fact]
    public void Running_the_repair_again_changes_nothing()
    {
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);
    }
}
