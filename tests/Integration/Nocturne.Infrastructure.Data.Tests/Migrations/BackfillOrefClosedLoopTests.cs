using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>BackfillOrefClosedLoop</c> on a real PostgreSQL as the migrator, which row level security binds,
/// over two tenants holding Trio, AAPS, OpenAPS and Loop snapshots, and a tenant with more than a page of Trio
/// rows; then runs its SQL again.
/// </summary>
public class BackfillOrefClosedLoopFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261204172057_AddExerciseAdjustmentSettings";
    private const string Migration = "20261206002023_BackfillOrefClosedLoop";

    internal static readonly Guid TenantA = Guid.Parse("a5120000-4444-7444-8444-444444444444");
    internal static readonly Guid TenantB = Guid.Parse("b5120000-4444-7444-8444-444444444444");
    internal static readonly Guid Bulk = Guid.Parse("c5120000-4444-7444-8444-444444444444");

    internal static readonly Guid TrioClosed = Row(1);
    internal static readonly Guid TrioOpen = Row(2);
    internal static readonly Guid TrioBasalTesting = Row(3);
    internal static readonly Guid TrioNoMode = Row(4);
    internal static readonly Guid TrioUnknownMode = Row(5);
    internal static readonly Guid TrioOpenWithClosedPump = Row(6);
    internal static readonly Guid TrioAlreadyStamped = Row(7);
    internal static readonly Guid AapsClosed = Row(8);
    internal static readonly Guid AapsOpen = Row(9);
    internal static readonly Guid AapsPolishPumpSuspended = Row(10);
    internal static readonly Guid AapsUnknownStatus = Row(11);
    internal static readonly Guid AapsNoPump = Row(12);
    internal static readonly Guid AapsLabelledOpenAps = Row(13);
    internal static readonly Guid OpenApsNoPump = Row(14);
    internal static readonly Guid LoopWithAapsStatus = Row(15);
    internal static readonly Guid AapsInTenantB = Row(16);
    internal static readonly Guid AapsPumpOfAnotherTenant = Row(17);
    internal static readonly Guid AapsLowGlucoseSuspend = Row(18);
    internal static readonly Guid TrioDeleted = Row(19);
    internal static readonly Guid AapsDeleted = Row(20);
    internal static readonly Guid AapsWithOnlyADeletedPump = Row(21);

    internal const int BulkRows = BackfillOrefClosedLoop.PageSize + 5;

    private string _migrator = string.Empty;

    internal Dictionary<Guid, bool?> Seeded { get; private set; } = [];
    internal Dictionary<Guid, bool?> AfterUp { get; private set; } = [];
    internal Dictionary<Guid, bool?> AfterSecondRun { get; private set; } = [];
    internal int BulkClosed { get; private set; }

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "backfill_oref_closed_loop");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB, Bulk })
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"oref-{tenant:N}", "oref");

        await InsertAsync(TenantA, TrioClosed, "Trio", dosingMode: "closed");
        await InsertAsync(TenantA, TrioOpen, "Trio", dosingMode: "open");
        await InsertAsync(TenantA, TrioBasalTesting, "Trio", dosingMode: "basalTesting");
        await InsertAsync(TenantA, TrioNoMode, "Trio");
        await InsertAsync(TenantA, TrioUnknownMode, "Trio", dosingMode: "somethingNew");
        await InsertAsync(TenantA, TrioOpenWithClosedPump, "Trio", dosingMode: "open", pumpStatus: "Closed Loop");
        await InsertAsync(TenantA, TrioAlreadyStamped, "Trio", dosingMode: "open", closedLoop: true);
        await InsertAsync(TenantA, AapsClosed, "AndroidAps", pumpStatus: "Closed Loop");
        await InsertAsync(TenantA, AapsOpen, "AndroidAps", pumpStatus: "Open Loop");
        await InsertAsync(TenantA, AapsPolishPumpSuspended, "AndroidAps", pumpStatus: "Pompa wstrzymana");
        await InsertAsync(TenantA, AapsUnknownStatus, "AndroidAps", pumpStatus: "Normal");
        await InsertAsync(TenantA, AapsNoPump, "AndroidAps");
        await InsertAsync(TenantA, AapsLabelledOpenAps, "OpenAps", pumpStatus: "Open Loop");
        await InsertAsync(TenantA, OpenApsNoPump, "OpenAps");
        await InsertAsync(TenantA, LoopWithAapsStatus, "Loop", pumpStatus: "Open Loop");
        await InsertAsync(TenantB, AapsInTenantB, "AndroidAps", pumpStatus: "Open Loop");
        await InsertAsync(TenantA, AapsPumpOfAnotherTenant, "AndroidAps", pumpStatus: "Open Loop", pumpTenant: TenantB);
        await InsertAsync(TenantA, AapsLowGlucoseSuspend, "AndroidAps", pumpStatus: "Low Glucose Suspend");
        await InsertAsync(TenantA, TrioDeleted, "Trio", dosingMode: "closed", deleted: true);
        await InsertAsync(TenantA, AapsDeleted, "AndroidAps", pumpStatus: "Closed Loop", deleted: true);
        await InsertAsync(TenantA, AapsWithOnlyADeletedPump, "AndroidAps", pumpStatus: "Closed Loop", pumpDeleted: true);

        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, Bulk, $"""
            INSERT INTO aps_snapshots (id, tenant_id, "timestamp", aps_system, enacted, additional_properties)
            SELECT gen_random_uuid(), '{Bulk}', now() - n * interval '1 second', 'Trio', false,
                   {Extras("closed")}
            FROM generate_series(1, {BulkRows}) AS n;
            """);

        Seeded = await ReadAsync();
        await MigrateToAsync(Migration);
        AfterUp = await ReadAsync();
        BulkClosed = await BulkCountAsync("closed_loop IS TRUE");

        await NpgsqlTestCommands.ExecuteAsync(_migrator, BackfillOrefClosedLoop.TrioSql);
        await NpgsqlTestCommands.ExecuteAsync(_migrator, BackfillOrefClosedLoop.AapsSql);
        AfterSecondRun = await ReadAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task InsertAsync(
        Guid tenant, Guid id, string system, string? dosingMode = null, string? pumpStatus = null,
        bool? closedLoop = null, Guid? pumpTenant = null, bool deleted = false, bool pumpDeleted = false)
    {
        var correlation = Guid.NewGuid();
        var extras = dosingMode is null ? "NULL" : Extras(dosingMode);
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO aps_snapshots
                (id, tenant_id, "timestamp", aps_system, enacted, correlation_id, additional_properties, closed_loop,
                 deleted_at, deleted_by_user)
            VALUES ('{id}', '{tenant}', now(), '{system}', false, '{correlation}', {extras},
                    {(closedLoop is { } stamped ? (stamped ? "true" : "false") : "NULL")},
                    {(deleted ? "now()" : "NULL")}, {deleted});
            """);

        if (pumpStatus is null)
            return;

        var owner = pumpTenant ?? tenant;
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, owner, $"""
            INSERT INTO pump_snapshots (id, tenant_id, "timestamp", correlation_id, pump_status, deleted_at, deleted_by_user)
            VALUES (gen_random_uuid(), '{owner}', now(), '{correlation}', '{pumpStatus}',
                    {(pumpDeleted ? "now()" : "NULL")}, {pumpDeleted});
            """);
    }

    private static string Extras(string dosingMode) =>
        "'{\"uploaded:openaps\":{\"dosingMode\":\"" + dosingMode + "\"}}'::jsonb";

    private async Task<Dictionary<Guid, bool?>> ReadAsync()
    {
        var rows = new Dictionary<Guid, bool?>();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
            await conn.PinTenantAsync(tenant);
            var read = await conn.QueryAsync(
                "SELECT id, closed_loop FROM aps_snapshots",
                r => (r.GetGuid(0), r.IsDBNull(1) ? (bool?)null : r.GetBoolean(1)));
            foreach (var (id, closed) in read)
                rows[id] = closed;
        }
        return rows;
    }

    private async Task<int> BulkCountAsync(string condition)
    {
        await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
        await conn.PinTenantAsync(Bulk);
        return (int)await conn.ScalarAsync<long>($"SELECT count(*) FROM aps_snapshots WHERE {condition}");
    }

    private static Guid Row(int n) => Guid.Parse($"e5120000-0000-7000-8000-{n:D12}");

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public partial class BackfillOrefClosedLoopTests(BackfillOrefClosedLoopFixture fixture)
    : IClassFixture<BackfillOrefClosedLoopFixture>
{
    [Fact]
    public void Up_sets_a_trio_row_from_its_dosing_mode()
    {
        fixture.AfterUp[BackfillOrefClosedLoopFixture.TrioClosed].Should().BeTrue();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.TrioOpen].Should().BeFalse();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.TrioBasalTesting].Should().BeFalse();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.TrioOpenWithClosedPump].Should().BeFalse();
    }

    [Fact]
    public void Up_leaves_a_trio_row_with_no_known_mode_unset()
    {
        fixture.AfterUp[BackfillOrefClosedLoopFixture.TrioNoMode].Should().BeNull();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.TrioUnknownMode].Should().BeNull();
    }

    [Fact]
    public void Up_sets_an_aaps_row_from_the_pump_status_of_its_device_status()
    {
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsClosed].Should().BeTrue();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsLowGlucoseSuspend].Should().BeTrue();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsOpen].Should().BeFalse();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsPolishPumpSuspended].Should().BeFalse();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsInTenantB].Should().BeFalse();
    }

    [Fact]
    public void Up_reads_an_aaps_row_labelled_OpenAps_by_its_pump_status()
    {
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsLabelledOpenAps].Should().BeFalse();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.OpenApsNoPump].Should().BeNull();
    }

    [Fact]
    public void Up_leaves_an_aaps_row_with_an_unknown_status_or_no_pump_unset()
    {
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsUnknownStatus].Should().BeNull();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsNoPump].Should().BeNull();
    }

    [Fact]
    public void Up_does_not_read_the_pump_of_another_tenant()
    {
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsPumpOfAnotherTenant].Should().BeNull();
    }

    [Fact]
    public void Up_leaves_a_soft_deleted_row_and_a_soft_deleted_pump_snapshot_alone()
    {
        fixture.AfterUp[BackfillOrefClosedLoopFixture.TrioDeleted].Should().BeNull();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsDeleted].Should().BeNull();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.AapsWithOnlyADeletedPump].Should().BeNull();
    }

    [Fact]
    public void Up_leaves_a_loop_row_alone()
    {
        fixture.AfterUp[BackfillOrefClosedLoopFixture.LoopWithAapsStatus].Should().BeNull();
    }

    [Fact]
    public void Up_leaves_a_row_that_already_has_a_value()
    {
        fixture.Seeded[BackfillOrefClosedLoopFixture.TrioAlreadyStamped].Should().BeTrue();
        fixture.AfterUp[BackfillOrefClosedLoopFixture.TrioAlreadyStamped].Should().BeTrue();
    }

    [Fact]
    public void Up_sets_every_page_of_a_tenant()
    {
        fixture.BulkClosed.Should().Be(BackfillOrefClosedLoopFixture.BulkRows);
    }

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);
    }

    [Fact]
    public void The_sql_lists_every_aaps_pump_status_of_the_table_and_no_other()
    {
        Listed(BackfillOrefClosedLoop.AapsSql).Should().BeEquivalentTo(OrefClosedLoop.AapsPumpStatuses);
    }

    [Fact]
    public void The_sql_lists_every_trio_dosing_mode_of_the_table_and_no_other()
    {
        Listed(BackfillOrefClosedLoop.TrioSql).Should().BeEquivalentTo(OrefClosedLoop.TrioDosingModes);
    }

    private static Dictionary<string, bool> Listed(string sql) =>
        ValueRow().Matches(sql).ToDictionary(
            match => match.Groups["text"].Value.Replace("''", "'"),
            match => match.Groups["closed"].Value == "true");

    [GeneratedRegex(@"\('(?<text>(?:[^']|'')*)', (?<closed>true|false)\)")]
    private static partial Regex ValueRow();
}
