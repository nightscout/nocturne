using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>ClearInventedCarbsHrFromSwitchSnapshots</c> on a real PostgreSQL as the migrator, over two
/// tenants holding profile activations whose snapshots carry a carb absorption rate of 20, with and without
/// a <c>carbs_hr</c> that reads as a number (a JSON number or a numeric string) in the <c>profileJson</c>
/// they were uploaded with.
/// </summary>
public class ClearInventedCarbsHrFromSwitchSnapshotsFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261207195956_AddActivityUpstreamFingerprints";
    private const string Migration = "20261207224233_ClearInventedCarbsHrFromSwitchSnapshots";

    internal static readonly Guid First = Guid.Parse("c1111111-1111-7111-8111-111111115179");
    internal static readonly Guid Second = Guid.Parse("c2222222-2222-7222-8222-222222225179");

    private static readonly DateTime Written = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);

    private string _migrator = string.Empty;
    private readonly Dictionary<string, (Guid Tenant, Guid Id)> _rows = [];

    internal Dictionary<string, ActivationRow> Before { get; private set; } = [];
    internal Dictionary<string, ActivationRow> AfterUp { get; private set; } = [];
    internal Dictionary<string, ActivationRow> AfterSecondRun { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "clear_invented_carbs_hr");
        _migrator = database.MigratorConnectionString;

        await NpgsqlTestCommands.SeedTenantAsync(_migrator, First);
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, Second);

        await SeedAsync(First, "no-carbs-hr", Snapshot("20"), Raw("""{"dia": 5}"""));
        await SeedAsync(First, "carbs-hr-set", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": 20}"""));
        await SeedAsync(First, "carbs-hr-numeric-string", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": "20"}"""));
        await SeedAsync(First, "carbs-hr-null", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": null}"""));
        await SeedAsync(First, "carbs-hr-blank", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": ""}"""));
        await SeedAsync(First, "carbs-hr-text", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": "abc"}"""));
        await SeedAsync(First, "carbs-hr-object", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": {"a": 1}}"""));
        await SeedAsync(First, "carbs-hr-tab-padded", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": "\t25"}"""));
        await SeedAsync(First, "carbs-hr-space-padded", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": " 20 "}"""));
        await SeedAsync(First, "carbs-hr-huge-exponent", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": "1e200000"}"""));
        await SeedAsync(First, "carbs-hr-out-of-range", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr": 1e12}"""));
        await SeedAsync(First, "profile-json-not-json", Snapshot("20"), Raw("not json"));
        await SeedAsync(First, "only-a-longer-key", Snapshot("20"), Raw("""{"dia": 5, "carbs_hr_high": 30}"""));
        await SeedAsync(First, "no-raw-json", Snapshot("20"), additionalProperties: """{"percentageOmitted": true}""");
        await SeedAsync(First, "no-residue", Snapshot("20"));
        await SeedAsync(First, "another-rate", Snapshot("35"), Raw("""{"dia": 5}"""));
        await SeedAsync(First, "no-rate", Snapshot(null), Raw("""{"dia": 5}"""));
        await SeedAsync(First, "ended-and-deleted", Snapshot("20"), Raw("""{"dia": 5}"""), deleted: true);
        await SeedAsync(Second, "other-tenant-no-carbs-hr", Snapshot("20"), Raw("""{"dia": 5}"""));
        await SeedAsync(Second, "other-tenant-carbs-hr-set", Snapshot("20"), Raw("""{"carbs_hr": 20}"""));

        Before = await RowsAsync();

        await MigrateToAsync(Migration);
        AfterUp = await RowsAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, ClearInventedCarbsHrFromSwitchSnapshots.RepairSql);
        AfterSecondRun = await RowsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string Snapshot(string? carbsHr) =>
        $$"""{"Units": "mg/dl", "Dia": 5.0{{(carbsHr is null ? "" : $", \"CarbsHr\": {carbsHr}")}}, "Timezone": "UTC"}""";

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

internal sealed record ActivationRow(Dictionary<string, string> Snapshot, DateTime SysUpdatedAt);

[Trait("Category", "Integration")]
public class ClearInventedCarbsHrFromSwitchSnapshotsTests(ClearInventedCarbsHrFromSwitchSnapshotsFixture fixture)
    : IClassFixture<ClearInventedCarbsHrFromSwitchSnapshotsFixture>
{
    [Theory]
    [InlineData("no-carbs-hr")]
    [InlineData("carbs-hr-null")]
    [InlineData("carbs-hr-blank")]
    [InlineData("carbs-hr-text")]
    [InlineData("carbs-hr-object")]
    [InlineData("carbs-hr-out-of-range")]
    [InlineData("carbs-hr-tab-padded")]
    [InlineData("carbs-hr-huge-exponent")]
    [InlineData("only-a-longer-key")]
    [InlineData("ended-and-deleted")]
    [InlineData("other-tenant-no-carbs-hr")]
    public void Up_removes_the_rate_where_the_uploaded_profile_set_none_in_every_tenant(string label)
    {
        fixture.Before[label].Snapshot.Should().ContainKey("CarbsHr");

        fixture.AfterUp[label].Snapshot.Should().NotContainKey("CarbsHr");
        fixture.AfterUp[label].Snapshot.Should().BeEquivalentTo(
            fixture.Before[label].Snapshot.Where(p => p.Key != "CarbsHr").ToDictionary(p => p.Key, p => p.Value));
        fixture.AfterUp[label].SysUpdatedAt.Should().BeAfter(fixture.Before[label].SysUpdatedAt);
    }

    [Theory]
    [InlineData("carbs-hr-set")]
    [InlineData("carbs-hr-numeric-string")]
    [InlineData("carbs-hr-space-padded")]
    [InlineData("profile-json-not-json")]
    [InlineData("no-raw-json")]
    [InlineData("no-residue")]
    [InlineData("another-rate")]
    [InlineData("no-rate")]
    [InlineData("other-tenant-carbs-hr-set")]
    public void Up_leaves_every_other_activation_as_it_was(string label)
    {
        fixture.AfterUp[label].Should().BeEquivalentTo(fixture.Before[label]);
    }

    [Fact]
    public void Running_the_repair_again_changes_nothing()
    {
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);
    }
}
