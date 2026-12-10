using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>ReclassifyAutomaticBoluses</c> on a real PostgreSQL as the migrator, which row level security binds, over
/// two tenants and a tenant with more than a page of rows to move; then runs its SQL again.
/// </summary>
public class ReclassifyAutomaticBolusesFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261207224233_ClearInventedCarbsHrFromSwitchSnapshots";
    private const string Migration = "20261208064217_ReclassifyAutomaticBoluses";

    internal static readonly Guid TenantA = Guid.Parse("a6126666-6666-7666-8666-666666666666");
    internal static readonly Guid TenantB = Guid.Parse("b6126666-6666-7666-8666-666666666666");
    internal static readonly Guid Bulk = Guid.Parse("c6126666-6666-7666-8666-666666666666");

    internal static readonly Guid AutomaticButManual = Row(1);
    internal static readonly Guid AlgorithmButNotAutomatic = Row(2);
    internal static readonly Guid AapsSmbType = Row(3);
    internal static readonly Guid AapsSmbFlag = Row(4);
    internal static readonly Guid AapsNormal = Row(5);
    internal static readonly Guid OpenApsCorrection = Row(6);
    internal static readonly Guid Manual = Row(7);
    internal static readonly Guid Algorithm = Row(8);
    internal static readonly Guid DeletedAutomaticButManual = Row(9);
    internal static readonly Guid InTenantB = Row(10);

    internal const int BulkRows = ReclassifyAutomaticBoluses.PageSize + 5;

    private string _migrator = string.Empty;

    internal Dictionary<Guid, StoredRow> Seeded { get; private set; } = [];
    internal Dictionary<Guid, StoredRow> AfterUp { get; private set; } = [];
    internal Dictionary<Guid, StoredRow> AfterSecondRun { get; private set; } = [];
    internal int BulkMoved { get; private set; }

    internal sealed record StoredRow(string Kind, bool Automatic, DateTime SysUpdatedAt, string? AdditionalProperties);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "reclassify_automatic_boluses");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB, Bulk })
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"bk-{tenant:N}", "bk");

        await InsertAsync(TenantA, AutomaticButManual, "Manual", true, """{"glooko":"automatic"}""");
        await InsertAsync(TenantA, AlgorithmButNotAutomatic, "Algorithm", false, null);
        await InsertAsync(TenantA, AapsSmbType, "Manual", false, """{"type":"SMB","isValid":true,"pumpType":"OMNIPOD_DASH"}""");
        await InsertAsync(TenantA, AapsSmbFlag, "Manual", false, """{"isSMB":true}""");
        await InsertAsync(TenantA, AapsNormal, "Manual", false, """{"type":"NORMAL","eventType":"Meal Bolus"}""");
        await InsertAsync(TenantA, OpenApsCorrection, "Manual", false, """{"enteredBy":"openaps://medtronic/722"}""");
        await InsertAsync(TenantA, Manual, "Manual", false, null);
        await InsertAsync(TenantA, Algorithm, "Algorithm", true, null);
        await InsertAsync(TenantA, DeletedAutomaticButManual, "Manual", true, null, deleted: true);
        await InsertAsync(TenantB, InTenantB, "Manual", true, null);

        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, Bulk, $$"""
            INSERT INTO boluses (id, tenant_id, "timestamp", insulin, automatic, bolus_kind)
            SELECT gen_random_uuid(), '{{Bulk}}', now() - make_interval(secs => n), 0.4, n % 2 = 0, 'Manual'
            FROM generate_series(1, {{BulkRows}}) AS n;
            """);

        Seeded = await ReadAsync();
        await MigrateToAsync(Migration);
        AfterUp = await ReadAsync();
        BulkMoved = await BulkCountAsync("bolus_kind = 'Algorithm'");

        await NpgsqlTestCommands.ExecuteAsync(_migrator, ReclassifyAutomaticBoluses.UpSql);
        AfterSecondRun = await ReadAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task InsertAsync(Guid tenant, Guid id, string kind, bool automatic, string? kept, bool deleted = false) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO boluses
                (id, tenant_id, "timestamp", insulin, automatic, bolus_kind, additional_properties, deleted_at, deleted_by_user)
            VALUES ('{id}', '{tenant}', now(), 0.3, {automatic}, '{kind}',
                    {(kept is null ? "NULL" : $"'{kept}'::jsonb")}, {(deleted ? "now()" : "NULL")}, {deleted});
            """);

    private async Task<Dictionary<Guid, StoredRow>> ReadAsync()
    {
        var rows = new Dictionary<Guid, StoredRow>();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
            await conn.PinTenantAsync(tenant);
            var read = await conn.QueryAsync(
                "SELECT id, bolus_kind, automatic, sys_updated_at, additional_properties::text FROM boluses",
                r => (r.GetGuid(0), new StoredRow(
                    r.GetString(1), r.GetBoolean(2), r.GetDateTime(3), r.IsDBNull(4) ? null : r.GetString(4))));
            foreach (var (id, row) in read)
                rows[id] = row;
        }
        return rows;
    }

    private async Task<int> BulkCountAsync(string condition)
    {
        await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
        await conn.PinTenantAsync(Bulk);
        return (int)await conn.ScalarAsync<long>($"SELECT count(*) FROM boluses WHERE {condition}");
    }

    private static Guid Row(int n) => Guid.Parse($"e6126000-0000-7000-8000-{n:D12}");

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class ReclassifyAutomaticBolusesTests(ReclassifyAutomaticBolusesFixture fixture)
    : IClassFixture<ReclassifyAutomaticBolusesFixture>
{
    [Fact]
    public void Up_makes_an_automatic_bolus_stored_as_manual_an_algorithm_bolus() =>
        fixture.AfterUp[ReclassifyAutomaticBolusesFixture.AutomaticButManual]
            .Should().Be(fixture.Seeded[ReclassifyAutomaticBolusesFixture.AutomaticButManual] with { Kind = "Algorithm" });

    [Fact]
    public void Up_makes_an_algorithm_bolus_not_flagged_automatic_automatic() =>
        fixture.AfterUp[ReclassifyAutomaticBolusesFixture.AlgorithmButNotAutomatic]
            .Should().Be(fixture.Seeded[ReclassifyAutomaticBolusesFixture.AlgorithmButNotAutomatic] with { Automatic = true });

    [Fact]
    public void Up_makes_an_aaps_smb_by_its_kept_type_or_flag_an_algorithm_bolus_and_keeps_its_fields()
    {
        foreach (var id in new[] { ReclassifyAutomaticBolusesFixture.AapsSmbType, ReclassifyAutomaticBolusesFixture.AapsSmbFlag })
            fixture.AfterUp[id].Should().Be(fixture.Seeded[id] with { Kind = "Algorithm", Automatic = true }, id.ToString());
    }

    [Fact]
    public void Up_leaves_manual_boluses_an_untyped_correction_and_deleted_rows()
    {
        foreach (var id in new[]
                 {
                     ReclassifyAutomaticBolusesFixture.AapsNormal,
                     ReclassifyAutomaticBolusesFixture.OpenApsCorrection,
                     ReclassifyAutomaticBolusesFixture.Manual,
                     ReclassifyAutomaticBolusesFixture.Algorithm,
                     ReclassifyAutomaticBolusesFixture.DeletedAutomaticButManual,
                 })
            fixture.AfterUp[id].Should().Be(fixture.Seeded[id], id.ToString());
    }

    [Fact]
    public void Up_moves_the_rows_of_every_tenant() =>
        fixture.AfterUp[ReclassifyAutomaticBolusesFixture.InTenantB].Kind.Should().Be("Algorithm");

    [Fact]
    public void Up_moves_every_page_of_a_tenant() =>
        fixture.BulkMoved.Should().Be(ReclassifyAutomaticBolusesFixture.BulkRows / 2);

    [Fact]
    public void Running_it_again_changes_nothing() =>
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);
}
