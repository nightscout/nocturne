using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>BackfillTempBasalOriginFromAapsType</c> on a real PostgreSQL as the migrator, which row level
/// security binds, over two tenants and a tenant with more than a page of rows to move; then runs its SQL again,
/// and takes it down.
/// </summary>
public class BackfillTempBasalOriginFromAapsTypeFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261205233900_AddQualityToSensorGlucose";
    private const string Migration = "20261206052621_BackfillTempBasalOriginFromAapsType";

    internal static readonly Guid TenantA = Guid.Parse("a5126666-6666-7666-8666-666666666666");
    internal static readonly Guid TenantB = Guid.Parse("b5126666-6666-7666-8666-666666666666");
    internal static readonly Guid Bulk = Guid.Parse("c5126666-6666-7666-8666-666666666666");

    internal static readonly Guid FakeExtended = Row(1);
    internal static readonly Guid Superbolus = Row(2);
    internal static readonly Guid Normal = Row(3);
    internal static readonly Guid PumpSuspend = Row(4);
    internal static readonly Guid DeletedFakeExtended = Row(5);
    internal static readonly Guid InTenantB = Row(6);
    internal static readonly Guid NoType = Row(7);
    internal static readonly Guid UploadedAutomatic = Row(8);
    internal static readonly Guid EditedToManual = Row(9);
    internal static readonly Guid NoEvidence = Row(10);
    internal static readonly Guid NoEvidenceAutomatic = Row(11);

    internal const int BulkRows = BackfillTempBasalOriginFromAapsType.PageSize + 5;

    private string _migrator = string.Empty;

    internal Dictionary<Guid, StoredRow> Seeded { get; private set; } = [];
    internal Dictionary<Guid, StoredRow> AfterUp { get; private set; } = [];
    internal Dictionary<Guid, StoredRow> AfterSecondRun { get; private set; } = [];
    internal Dictionary<Guid, StoredRow> AfterDown { get; private set; } = [];
    internal int BulkMoved { get; private set; }

    internal sealed record StoredRow(string Origin, string? Evidence, string? AdditionalProperties);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "backfill_temp_basal_aaps_type");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB, Bulk })
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"tb-{tenant:N}", "tb");

        await InsertAsync(TenantA, FakeExtended, "Algorithm", """{"type":"FAKE_EXTENDED","isValid":true}""", "Uploader");
        await InsertAsync(TenantA, UploadedAutomatic, "Algorithm", """{"type":"FAKE_EXTENDED","automatic":true}""", "Reported");
        await InsertAsync(TenantA, EditedToManual, "Manual", """{"type":"SUPERBOLUS"}""", "Reported");
        await InsertAsync(TenantA, NoEvidence, "Manual", """{"type":"SUPERBOLUS"}""", null);
        await InsertAsync(TenantA, NoEvidenceAutomatic, "Algorithm", """{"type":"SUPERBOLUS","automatic":true}""", null);
        await InsertAsync(TenantA, Superbolus, "Manual", """{"type":"SUPERBOLUS"}""", "Uploader");
        await InsertAsync(TenantA, Normal, "Algorithm", """{"type":"NORMAL"}""", "Uploader");
        await InsertAsync(TenantA, PumpSuspend, "Suspended", """{"type":"PUMP_SUSPEND"}""", "Reported");
        await InsertAsync(TenantA, DeletedFakeExtended, "Algorithm", """{"type":"FAKE_EXTENDED"}""", "Uploader", deleted: true);
        await InsertAsync(TenantB, InTenantB, "Algorithm", """{"type":"FAKE_EXTENDED"}""", "Uploader");
        await InsertAsync(TenantA, NoType, "Algorithm", null, "Uploader");

        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, Bulk, $$"""
            INSERT INTO temp_basals (id, tenant_id, start_timestamp, origin, additional_properties)
            SELECT gen_random_uuid(), '{{Bulk}}', now() - make_interval(secs => n), 'Algorithm',
                   CASE WHEN n % 2 = 0 THEN '{"type":"FAKE_EXTENDED"}'::jsonb ELSE '{"type":"NORMAL"}'::jsonb END
            FROM generate_series(1, {{BulkRows}}) AS n;
            """);

        Seeded = await ReadAsync();
        await MigrateToAsync(Migration);
        AfterUp = await ReadAsync();
        BulkMoved = await BulkCountAsync("origin = 'ExtendedBolus'");

        await NpgsqlTestCommands.ExecuteAsync(_migrator, BackfillTempBasalOriginFromAapsType.UpSql);
        AfterSecondRun = await ReadAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, BackfillTempBasalOriginFromAapsType.DownSql);
        AfterDown = await ReadAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task InsertAsync(Guid tenant, Guid id, string origin, string? kept, string? evidence, bool deleted = false) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO temp_basals
                (id, tenant_id, start_timestamp, origin, origin_evidence, additional_properties, deleted_at, deleted_by_user)
            VALUES ('{id}', '{tenant}', now(), '{origin}', {(evidence is null ? "NULL" : $"'{evidence}'")},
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
                "SELECT id, origin, origin_evidence, additional_properties::text FROM temp_basals",
                r => (r.GetGuid(0), new StoredRow(
                    r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3))));
            foreach (var (id, row) in read)
                rows[id] = row;
        }
        return rows;
    }

    private async Task<int> BulkCountAsync(string condition)
    {
        await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
        await conn.PinTenantAsync(Bulk);
        return (int)await conn.ScalarAsync<long>($"SELECT count(*) FROM temp_basals WHERE {condition}");
    }

    private static Guid Row(int n) => Guid.Parse($"e5126000-0000-7000-8000-{n:D12}");

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class BackfillTempBasalOriginFromAapsTypeTests(BackfillTempBasalOriginFromAapsTypeFixture fixture)
    : IClassFixture<BackfillTempBasalOriginFromAapsTypeFixture>
{
    [Fact]
    public void Up_gives_a_defaulted_fake_extended_row_the_extended_bolus_origin_as_reported_and_keeps_its_fields()
    {
        var row = fixture.AfterUp[BackfillTempBasalOriginFromAapsTypeFixture.FakeExtended];
        row.Origin.Should().Be("ExtendedBolus");
        row.Evidence.Should().Be("Reported");
        row.AdditionalProperties.Should().Be(fixture.Seeded[BackfillTempBasalOriginFromAapsTypeFixture.FakeExtended].AdditionalProperties);
    }

    [Fact]
    public void Up_reads_a_row_with_no_stored_evidence_and_no_automatic_flag_as_a_default() =>
        fixture.AfterUp[BackfillTempBasalOriginFromAapsTypeFixture.NoEvidence].Should()
            .Be(new BackfillTempBasalOriginFromAapsTypeFixture.StoredRow("Superbolus", "Reported", """{"type": "SUPERBOLUS"}"""));

    [Fact]
    public void Up_leaves_a_row_whose_origin_an_uploaded_automatic_flag_or_an_edit_states()
    {
        foreach (var id in new[]
                 {
                     BackfillTempBasalOriginFromAapsTypeFixture.UploadedAutomatic,
                     BackfillTempBasalOriginFromAapsTypeFixture.EditedToManual,
                     BackfillTempBasalOriginFromAapsTypeFixture.NoEvidenceAutomatic,
                 })
            fixture.AfterUp[id].Should().Be(fixture.Seeded[id], id.ToString());
    }

    [Fact]
    public void Up_gives_a_superbolus_row_the_superbolus_origin_and_keeps_its_type() =>
        fixture.AfterUp[BackfillTempBasalOriginFromAapsTypeFixture.Superbolus]
            .Should().Be(new BackfillTempBasalOriginFromAapsTypeFixture.StoredRow("Superbolus", "Reported", """{"type": "SUPERBOLUS"}"""));

    [Fact]
    public void Up_moves_the_rows_of_every_tenant() =>
        fixture.AfterUp[BackfillTempBasalOriginFromAapsTypeFixture.InTenantB].Origin.Should().Be("ExtendedBolus");

    [Fact]
    public void Up_leaves_normal_suspend_untyped_and_deleted_rows()
    {
        foreach (var id in new[]
                 {
                     BackfillTempBasalOriginFromAapsTypeFixture.Normal,
                     BackfillTempBasalOriginFromAapsTypeFixture.PumpSuspend,
                     BackfillTempBasalOriginFromAapsTypeFixture.DeletedFakeExtended,
                     BackfillTempBasalOriginFromAapsTypeFixture.NoType,
                 })
            fixture.AfterUp[id].Should().Be(fixture.Seeded[id], id.ToString());
    }

    [Fact]
    public void Up_moves_every_page_of_a_tenant() =>
        fixture.BulkMoved.Should().Be(BackfillTempBasalOriginFromAapsTypeFixture.BulkRows / 2);

    [Fact]
    public void Running_it_again_changes_nothing() =>
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);

    [Fact]
    public void Down_reads_both_kinds_as_manual()
    {
        foreach (var id in new[]
                 {
                     BackfillTempBasalOriginFromAapsTypeFixture.FakeExtended,
                     BackfillTempBasalOriginFromAapsTypeFixture.Superbolus,
                     BackfillTempBasalOriginFromAapsTypeFixture.NoEvidence,
                     BackfillTempBasalOriginFromAapsTypeFixture.InTenantB,
                 })
            fixture.AfterDown[id].Origin.Should().Be("Manual", id.ToString());
    }
}
