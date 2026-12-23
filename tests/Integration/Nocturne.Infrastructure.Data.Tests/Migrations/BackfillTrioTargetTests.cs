using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>BackfillTrioTarget</c> on a real PostgreSQL as the migrator, which row level security binds, over two
/// tenants; then runs its SQL again on the rows it left empty, two to a page.
/// </summary>
public class BackfillTrioTargetFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261223191059_ClearUploaderNameSourceOnImportedStateSpans";
    private const string Migration = "20261223212212_BackfillTrioTarget";

    private const string Earlier = "2026-12-01T12:00:00.000Z";
    private const string Later = "2026-12-01T12:05:00.000Z";

    /// <param name="Suggested">The stored <c>suggested_json</c>.</param>
    /// <param name="Enacted">The stored <c>enacted_json</c>.</param>
    /// <param name="Expected">The <c>target_bg</c> after the migration.</param>
    /// <param name="Stored">The <c>target_bg</c> before it.</param>
    /// <param name="System">The stored <c>aps_system</c>.</param>
    /// <param name="Deleted">Whether the row is soft-deleted.</param>
    /// <param name="SqlOnly">The migration leaves a row empty that an upload would fill.</param>
    internal sealed record Case(
        string? Suggested, string? Enacted, double? Expected,
        double? Stored = null, string System = "Trio", bool Deleted = false, bool SqlOnly = false);

    internal static readonly IReadOnlyDictionary<string, Case> Cases = new Dictionary<string, Case>
    {
        ["targetBG"] = new("""{"targetBG":100,"current_target":110,"target_bg":120}""", null, 100),
        ["current_target in mg/dL"] = new("""{"current_target":110,"target_bg":120}""", null, 110),
        ["current_target in mmol/L"] = new("""{"current_target":5.6}""", null, 5.6 * GlucoseConstants.MgdlPerMmol),
        ["target_bg"] = new(null, """{"target_bg":120}""", 120),
        ["below the ceiling"] = new("""{"current_target":29.9}""", null, 29.9 * GlucoseConstants.MgdlPerMmol),
        ["at the ceiling"] = new("""{"current_target":30}""", null, 30),
        ["zero is passed over"] = new("""{"targetBG":0,"current_target":110}""", null, 110),
        ["null is passed over"] = new("""{"current_target":null,"target_bg":120}""", null, 120),
        ["text is passed over"] = new("""{"current_target":"110","target_bg":120}""", null, 120),
        ["too large is passed over"] = new("""{"current_target":1e999,"target_bg":120}""", null, 120),
        ["no target"] = new("""{"bg":120}""", """{"bg":120}""", null),
        ["no command"] = new(null, null, null),
        ["suggested later"] = Both(Later, Earlier, 90),
        ["enacted later"] = Both(Earlier, Later, 130),
        ["a tie is enacted"] = Both(Later, Later, 130),
        ["later by its offset"] = Both("2026-12-01T09:05:00-03:00", Earlier, 90),
        ["only suggested has a time"] = Both(Earlier, null, 90),
        ["only enacted has a time"] = Both(null, Earlier, 130),
        ["neither has a time"] = Both(null, null, 130),
        ["the freshest has no target"] = new(
            $$"""{"timestamp":"{{Later}}","bg":120}""", $$"""{"timestamp":"{{Earlier}}","current_target":130}""", null),
        ["a time SQL does not read"] = Both("Tue Dec 01 2026 12:05:00 GMT+0000 (UTC)", Earlier, null) with { SqlOnly = true },
        ["a day that does not exist"] = Both("2026-02-30T12:00:00Z", Earlier, null) with { SqlOnly = true },
        ["already set"] = new("""{"current_target":110}""", null, 95, Stored: 95),
        ["deleted"] = new("""{"current_target":110}""", null, null, Deleted: true),
        ["AAPS"] = new("""{"current_target":110}""", null, null, System: "AndroidAps"),
    };

    private static Case Both(string? suggestedAt, string? enactedAt, double? expected) =>
        new(Command(suggestedAt, 90), Command(enactedAt, 130), expected);

    private static string Command(string? at, int target) => at is null
        ? $$"""{"current_target":{{target}}}"""
        : $$"""{"timestamp":"{{at}}","current_target":{{target}}}""";

    private static readonly Guid TenantA = Guid.Parse("a5123000-4444-7444-8444-444444444444");
    private static readonly Guid TenantB = Guid.Parse("b5123000-4444-7444-8444-444444444444");

    private string _migrator = string.Empty;

    internal Dictionary<(Guid Tenant, string Case), (double? Target, DateTime UpdatedAt)> Seeded { get; private set; } = [];
    internal Dictionary<(Guid Tenant, string Case), (double? Target, DateTime UpdatedAt)> AfterUp { get; private set; } = [];
    internal Dictionary<(Guid Tenant, string Case), (double? Target, DateTime UpdatedAt)> AfterPagedRun { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "backfill_trio_target");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"trio-{tenant:N}", "trio");
            await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, string.Join('\n', Cases.Select(c => $"""
                INSERT INTO aps_snapshots
                    (id, tenant_id, "timestamp", aps_system, enacted, device, suggested_json, enacted_json, target_bg,
                     deleted_at, deleted_by_user)
                VALUES (gen_random_uuid(), '{tenant}', now(), '{c.Value.System}', false, '{c.Key}',
                        {Jsonb(c.Value.Suggested)}, {Jsonb(c.Value.Enacted)},
                        {c.Value.Stored?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"},
                        {(c.Value.Deleted ? "now()" : "NULL")}, {c.Value.Deleted});
                """)));
        }

        Seeded = await ReadAsync();
        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator)))
            await context.GetService<IMigrator>().MigrateAsync(Migration);
        AfterUp = await ReadAsync();

        foreach (var tenant in new[] { TenantA, TenantB })
            await NpgsqlTestCommands.ExecuteAsTenantAsync(
                _migrator, tenant, "UPDATE aps_snapshots SET target_bg = NULL WHERE device <> 'already set';");
        await NpgsqlTestCommands.ExecuteAsync(_migrator, BackfillTrioTarget.UpSql(pageSize: 2));
        AfterPagedRun = await ReadAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string Jsonb(string? json) => json is null ? "NULL" : $"'{json}'::jsonb";

    private async Task<Dictionary<(Guid, string), (double?, DateTime)>> ReadAsync()
    {
        var rows = new Dictionary<(Guid, string), (double?, DateTime)>();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
            await conn.PinTenantAsync(tenant);
            foreach (var (name, target, updatedAt) in await conn.QueryAsync(
                "SELECT device, target_bg, sys_updated_at FROM aps_snapshots",
                r => (r.GetString(0), r.IsDBNull(1) ? (double?)null : r.GetDouble(1), r.GetDateTime(2))))
                rows[(tenant, name)] = (target, updatedAt);
        }
        return rows;
    }
}

[Trait("Category", "Integration")]
public class BackfillTrioTargetTests(BackfillTrioTargetFixture fixture) : IClassFixture<BackfillTrioTargetFixture>
{
    public static TheoryData<string> CaseNames => [.. BackfillTrioTargetFixture.Cases.Keys];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Up_gives_each_row_of_every_tenant_its_target(string name)
    {
        var expected = BackfillTrioTargetFixture.Cases[name].Expected;

        fixture.AfterUp.Where(row => row.Key.Case == name).Select(row => row.Value.Target)
            .Should().Equal(expected, expected);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Up_reads_a_stored_command_as_an_upload_is_read(string name)
    {
        var row = BackfillTrioTargetFixture.Cases[name];
        if (row is not { System: "Trio", Stored: null, Deleted: false, SqlOnly: false })
            return;

        ApsStoredColumns.TargetMgdl(ApsStoredColumns.StoredFreshestCommand(
                new ApsSnapshot { SuggestedJson = row.Suggested, EnactedJson = row.Enacted }))
            .Should().Be(row.Expected);
    }

    [Fact]
    public void Up_leaves_the_change_time_of_every_row()
    {
        fixture.AfterUp.ToDictionary(row => row.Key, row => row.Value.UpdatedAt)
            .Should().Equal(fixture.Seeded.ToDictionary(row => row.Key, row => row.Value.UpdatedAt));
    }

    [Fact]
    public void Small_pages_reach_every_row()
    {
        fixture.AfterPagedRun.Should().Equal(fixture.AfterUp);
    }
}
