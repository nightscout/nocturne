using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <see cref="TrioTargetBackfill"/> on a real PostgreSQL as the API's role, over two tenants: from one tenant for
/// the other, then for each, two rows to a page and each page a call of its own, then again.
/// </summary>
public class TrioTargetBackfillFixture() : MigratedDatabase("trio_target_backfill")
{
    private const string Earlier = "2026-12-01T12:00:00.000Z";
    private const string Later = "2026-12-01T12:05:00.000Z";

    /// <param name="Suggested">The stored <c>suggested_json</c>.</param>
    /// <param name="Enacted">The stored <c>enacted_json</c>.</param>
    /// <param name="Expected">The <c>target_bg</c> after the backfill.</param>
    /// <param name="Stored">The <c>target_bg</c> before it.</param>
    /// <param name="System">The stored <c>aps_system</c>.</param>
    /// <param name="Deleted">Whether the row is soft-deleted.</param>
    /// <param name="SqlOnly">The backfill leaves a row empty that an upload would fill.</param>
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

    internal Dictionary<(Guid Tenant, string Case), (double? Target, DateTime UpdatedAt)> Seeded { get; private set; } = [];
    internal Dictionary<(Guid Tenant, string Case), (double? Target, DateTime UpdatedAt)> Filled { get; private set; } = [];
    internal int CrossTenantChanged { get; private set; }
    internal int Changed { get; private set; }
    internal int RerunChanged { get; private set; }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await NpgsqlTestCommands.SeedTenantAsync(MigratorConnectionString, tenant, $"trio-{tenant:N}", "trio");
            await NpgsqlTestCommands.ExecuteAsTenantAsync(MigratorConnectionString, tenant, string.Join('\n', Cases.Select(c => $"""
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
        CrossTenantChanged = await FillAsync(pinnedTo: TenantA, tenant: TenantB, pageSize: 500);
        Changed = await FillAsync(TenantA, TenantA, pageSize: 2) + await FillAsync(TenantB, TenantB, pageSize: 2);
        Filled = await ReadAsync();
        RerunChanged = await FillAsync(TenantA, TenantA, pageSize: 500) + await FillAsync(TenantB, TenantB, pageSize: 500);
    }

    private async Task<int> FillAsync(Guid pinnedTo, Guid tenant, int pageSize)
    {
        var changed = 0;
        (DateTime At, Guid Id)? after = null;
        do
        {
            await using var db = TestContexts.Context(AppConnectionString, pinnedTo);
            var pass = await TrioTargetBackfill.FillTenantAsync(
                db, tenant, after, maxPages: 1, pageSize, TimeSpan.Zero, TimeSpan.Zero, CancellationToken.None);
            changed += pass.Changed;
            after = pass.Next;
        }
        while (after is not null);

        return changed;
    }

    private static string Jsonb(string? json) => json is null ? "NULL" : $"'{json}'::jsonb";

    private async Task<Dictionary<(Guid, string), (double?, DateTime)>> ReadAsync()
    {
        var rows = new Dictionary<(Guid, string), (double?, DateTime)>();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await using var conn = await NpgsqlTestCommands.OpenAsync(MigratorConnectionString);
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
public class TrioTargetBackfillTests(TrioTargetBackfillFixture fixture) : IClassFixture<TrioTargetBackfillFixture>
{
    public static TheoryData<string> CaseNames => [.. TrioTargetBackfillFixture.Cases.Keys];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void The_backfill_gives_each_row_of_every_tenant_its_target(string name)
    {
        var expected = TrioTargetBackfillFixture.Cases[name].Expected;

        fixture.Filled.Where(row => row.Key.Case == name).Select(row => row.Value.Target)
            .Should().Equal(expected, expected);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void The_backfill_reads_a_stored_command_as_an_upload_is_read(string name)
    {
        var row = TrioTargetBackfillFixture.Cases[name];
        if (row is not { System: "Trio", Stored: null, Deleted: false, SqlOnly: false })
            return;

        ApsStoredColumns.TargetMgdl(ApsStoredColumns.StoredFreshestCommand(
                new ApsSnapshot { SuggestedJson = row.Suggested, EnactedJson = row.Enacted }))
            .Should().Be(row.Expected);
    }

    [Fact]
    public void The_backfill_leaves_the_change_time_of_every_row()
    {
        fixture.Filled.ToDictionary(row => row.Key, row => row.Value.UpdatedAt)
            .Should().Equal(fixture.Seeded.ToDictionary(row => row.Key, row => row.Value.UpdatedAt));
    }

    [Fact]
    public void Only_a_row_that_got_a_target_counts_and_a_rerun_writes_nothing()
    {
        var filled = TrioTargetBackfillFixture.Cases.Values.Count(row => row.Expected is not null && row.Stored is null);

        fixture.Changed.Should().Be(2 * filled);
        fixture.RerunChanged.Should().Be(0);
    }

    [Fact]
    public void A_context_pinned_to_one_tenant_fills_none_of_anothers_rows()
    {
        fixture.CrossTenantChanged.Should().Be(0);
    }

    /// <summary>
    /// The fill waits on the row an upload holds, then reads the target from the upload's command, not from the one it
    /// replaced.
    /// </summary>
    [Fact]
    public async Task A_row_an_upload_changes_meanwhile_gets_the_target_of_the_upload()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(fixture.MigratorConnectionString, tenant, $"trio-{tenant:N}", "trio");
        await NpgsqlTestCommands.ExecuteAsTenantAsync(fixture.MigratorConnectionString, tenant, $$"""
            INSERT INTO aps_snapshots (id, tenant_id, "timestamp", aps_system, enacted, suggested_json)
            VALUES (gen_random_uuid(), '{{tenant}}', now(), 'Trio', false, '{"current_target":110}');
            """);
        await using var upload = await NpgsqlTestCommands.OpenAsync(fixture.MigratorConnectionString);
        await upload.PinTenantAsync(tenant);
        await using var transaction = await upload.BeginTransactionAsync();
        await upload.ExecuteAsync("""UPDATE aps_snapshots SET suggested_json = '{"current_target":140}';""");

        var fill = Task.Run(async () =>
        {
            await using var db = TestContexts.Context(fixture.AppConnectionString, tenant);
            return await TrioTargetBackfill.FillTenantAsync(
                db, tenant, after: null, maxPages: 1, pageSize: 500, TimeSpan.Zero, TimeSpan.Zero, CancellationToken.None);
        });
        await PostgresLockWaits.UntilBlockedAsync(fixture.SuperuserConnectionString, fill);
        await transaction.CommitAsync();

        (await fill).Changed.Should().Be(1);
        (await upload.QueryAsync("SELECT target_bg FROM aps_snapshots", r => r.GetDouble(0))).Should().Equal(140);
    }
}
