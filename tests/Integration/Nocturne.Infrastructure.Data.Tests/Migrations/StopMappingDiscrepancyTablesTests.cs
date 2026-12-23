using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// After <c>StopMappingDiscrepancyTables</c> an older version, which has the two tables in its model,
/// still passes its row level security check at startup, on a new database and on an upgraded one.
/// </summary>
[Trait("Category", "Integration")]
public class StopMappingDiscrepancyTablesTests
{
    private const string PriorMigration = "20261223163533_AddMuteOrigin";

    private static readonly string[] Tables = ["discrepancy_analyses", "discrepancy_details"];

    private const string PolicyIds = """
        SELECT string_agg(oid::text, ',' ORDER BY polrelid::regclass::text) FROM pg_policy
        WHERE polname = 'share_category_read' AND polrelid::regclass::text LIKE 'discrepancy_%'
        """;

    [Fact]
    public async Task A_new_database_passes_the_check_of_a_version_that_maps_the_tables()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "stop_discrepancy_new");
        await using var connection = new NpgsqlConnection(database.MigratorConnectionString);
        var verify = () => DatabaseInitializationExtensions.VerifyRlsAsync(connection, Tables, NullLogger.Instance);
        await verify.Should().ThrowAsync<InvalidOperationException>("no migration before made the share policy");

        await MigrateAsync(database.MigratorConnectionString);

        await verify.Should().NotThrowAsync();
    }

    [Fact]
    public async Task The_policies_an_older_version_made_are_left_alone()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "stop_discrepancy_upgrade");
        foreach (var table in Tables)
            await NpgsqlTestCommands.ExecuteAsync(
                database.MigratorConnectionString, ShareRlsPolicy.BuildPolicySql(table, governingScope: null));
        var before = await NpgsqlTestCommands.ScalarAsync<string>(database.MigratorConnectionString, PolicyIds);
        before.Should().Contain(",", "both tables have the policy");

        await MigrateAsync(database.MigratorConnectionString);

        (await NpgsqlTestCommands.ScalarAsync<string>(database.MigratorConnectionString, PolicyIds)).Should().Be(before);
    }

    [Theory]
    [InlineData(null, null, 2)]
    [InlineData("app.history_clamped", "true", 1)]
    [InlineData("app.is_share", "true", 0)]
    public async Task The_policy_it_makes_hides_the_rows_from_shares_and_clamps_the_rest(
        string? setting, string? value, long visible)
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "stop_discrepancy_rows");
        var migrator = database.MigratorConnectionString;
        await MigrateAsync(migrator);
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(migrator, tenant, $"disc-{tenant:N}", "discrepancy");
        foreach (var age in new[] { "1 hour", "3 days" })
        {
            var id = Guid.NewGuid();
            await NpgsqlTestCommands.ExecuteAsTenantAsync(migrator, tenant, $"""
                INSERT INTO discrepancy_analyses (id, tenant_id, correlation_id, analysis_timestamp, request_method, request_path,
                    overall_match, status_code_match, body_match, total_processing_time_ms, summary, critical_discrepancy_count,
                    major_discrepancy_count, minor_discrepancy_count, nightscout_missing, nocturne_missing)
                VALUES ('{id}', '{tenant}', 't', now() - interval '{age}', 'GET', '/', 0, true, true, 0, '', 0, 0, 0, false, false);
                INSERT INTO discrepancy_details (id, tenant_id, analysis_id, discrepancy_type, severity, field, nightscout_value,
                    nocturne_value, description, recorded_at)
                VALUES (gen_random_uuid(), '{tenant}', '{id}', 0, 0, 'f', '', '', '', now() - interval '{age}');
                """);
        }

        await using var connection = new NpgsqlConnection(migrator);
        await connection.OpenAsync();
        foreach (var (name, content) in new (string?, string?)[] { ("app.current_tenant_id", tenant.ToString()), (setting, value) })
        {
            if (name is null)
                continue;
            await using var set = new NpgsqlCommand("SELECT set_config(@name, @value, false)", connection);
            set.Parameters.AddWithValue("name", name);
            set.Parameters.AddWithValue("value", content!);
            await set.ExecuteNonQueryAsync();
        }

        foreach (var table in Tables)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
            (await count.ExecuteScalarAsync()).Should().Be(visible, table);
        }
    }

    private static async Task MigrateAsync(string migrator)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator));
        await context.GetService<IMigrator>().MigrateAsync();
    }
}
