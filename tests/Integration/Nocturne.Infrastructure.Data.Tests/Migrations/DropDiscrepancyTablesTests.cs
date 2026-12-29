using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>DropDiscrepancyTables</c> as the migrator on a database where the removed compatibility proxy stored a
/// comparison, then reverts it.
/// </summary>
public class DropDiscrepancyTablesFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261228061743_AddAccessRequestTenant";
    private const string Migration = "20261229012859_DropDiscrepancyTables";

    private static readonly Guid Tenant = Guid.Parse("a1111111-1111-7111-8111-111111117119");

    private static readonly string[] Tables = ["discrepancy_analyses", "discrepancy_details"];

    /// <summary>Everything the catalog says of the two tables: owner, grants, row level security, columns, keys, indexes and policies.</summary>
    private const string Definition = """
        WITH t AS (SELECT * FROM pg_class WHERE relnamespace = 'public'::regnamespace AND relkind = 'r' AND relname LIKE 'discrepancy\_%')
        SELECT 'table ' || relname || ' ' || relowner::regrole || ' ' || relrowsecurity || ' ' || relforcerowsecurity || ' '
               || coalesce((SELECT string_agg(a::text, ',' ORDER BY a::text) FROM unnest(relacl) a), '') FROM t
        UNION ALL
        SELECT 'column ' || relname || ' ' || attnum || ' ' || attname || ' ' || format_type(atttypid, atttypmod) || ' ' || attnotnull || ' ' || atthasdef
          FROM t JOIN pg_attribute ON attrelid = t.oid AND attnum > 0 AND NOT attisdropped
        UNION ALL
        SELECT 'constraint ' || relname || ' ' || conname || ' ' || pg_get_constraintdef(c.oid) FROM t JOIN pg_constraint c ON conrelid = t.oid
        UNION ALL
        SELECT 'index ' || pg_get_indexdef(indexrelid) FROM t JOIN pg_index ON indrelid = t.oid
        UNION ALL
        SELECT 'policy ' || relname || ' ' || polname || ' ' || polpermissive || ' ' || polcmd::text || ' ' || polroles::text || ' '
               || coalesce(pg_get_expr(polqual, polrelid), '') || ' ' || coalesce(pg_get_expr(polwithcheck, polrelid), '')
          FROM t JOIN pg_policy ON polrelid = t.oid
        ORDER BY 1
        """;

    internal List<string> Before { get; private set; } = [];
    internal List<string> After { get; private set; } = [];
    internal List<string> Reverted { get; private set; } = [];
    internal bool OlderVersionStartsAfter { get; private set; }
    internal bool OlderVersionStartsReverted { get; private set; }

    public async Task InitializeAsync()
    {
        var migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "drop_discrepancy")).MigratorConnectionString;
        await SeedAsync(migrator);
        Before = await NpgsqlTestCommands.QueryAsync(migrator, Definition, row => row.GetString(0));

        await MigrateAsync(migrator, Migration);
        After = await NpgsqlTestCommands.QueryAsync(migrator, Definition, row => row.GetString(0));
        OlderVersionStartsAfter = await OlderVersionStartsAsync(migrator);

        await MigrateAsync(migrator, PriorMigration);
        Reverted = await NpgsqlTestCommands.QueryAsync(migrator, Definition, row => row.GetString(0));
        OlderVersionStartsReverted = await OlderVersionStartsAsync(migrator);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Whether the row level security check passes that a version with the two tables in its model runs when it starts.</summary>
    private static async Task<bool> OlderVersionStartsAsync(string migrator)
    {
        await using var connection = new NpgsqlConnection(migrator);
        try
        {
            await DatabaseInitializationExtensions.VerifyRlsAsync(connection, Tables, "nocturne_migrator", NullLogger.Instance);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task SeedAsync(string migrator)
    {
        await NpgsqlTestCommands.SeedTenantAsync(migrator, Tenant, "drop-discrepancy", "discrepancy");
        var id = Guid.NewGuid();
        await NpgsqlTestCommands.ExecuteAsTenantAsync(migrator, Tenant, $"""
            INSERT INTO discrepancy_analyses (id, tenant_id, correlation_id, analysis_timestamp, request_method, request_path,
                overall_match, status_code_match, body_match, total_processing_time_ms, summary, critical_discrepancy_count,
                major_discrepancy_count, minor_discrepancy_count, nightscout_missing, nocturne_missing)
            VALUES ('{id}', '{Tenant}', 't', now(), 'GET', '/', 0, true, true, 0, '', 0, 0, 0, false, false);
            INSERT INTO discrepancy_details (id, tenant_id, analysis_id, discrepancy_type, severity, field, nightscout_value,
                nocturne_value, description, recorded_at)
            VALUES (gen_random_uuid(), '{Tenant}', '{id}', 0, 0, 'f', '', '', '', now());
            """);
    }

    private static async Task MigrateAsync(string migrator, string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class DropDiscrepancyTablesTests(DropDiscrepancyTablesFixture fixture) : IClassFixture<DropDiscrepancyTablesFixture>
{
    [Fact]
    public void Both_tables_go_with_the_rows_they_hold()
    {
        fixture.Before.Should().Contain(line => line.StartsWith("table discrepancy_analyses"))
            .And.Contain(line => line.StartsWith("table discrepancy_details"));
        fixture.After.Should().BeEmpty();
    }

    [Fact]
    public void A_revert_makes_both_tables_again_as_they_were() =>
        fixture.Reverted.Should().Equal(fixture.Before);

    [Fact]
    public void A_version_that_maps_the_tables_starts_only_after_the_revert()
    {
        fixture.OlderVersionStartsAfter.Should().BeFalse();
        fixture.OlderVersionStartsReverted.Should().BeTrue();
    }
}
