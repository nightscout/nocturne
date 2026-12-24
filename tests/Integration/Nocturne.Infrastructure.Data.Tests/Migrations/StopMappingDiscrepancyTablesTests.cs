using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>StopMappingDiscrepancyTables</c> as the migrator on a database without the two share
/// policies, as one this version creates, and on one where an older version made them.
/// </summary>
public class StopMappingDiscrepancyTablesFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261224040218_AddInsulinRecommendationForCorrection";

    private const string PolicyIds = """
        SELECT string_agg(oid::text, ',' ORDER BY polrelid::regclass::text) FROM pg_policy
        WHERE polname = 'share_category_read' AND polrelid::regclass::text LIKE 'discrepancy_%'
        """;

    internal static readonly string[] Tables = ["discrepancy_analyses", "discrepancy_details"];

    internal static readonly Guid Tenant = Guid.Parse("a1111111-1111-7111-8111-111111117091");

    internal string NewDatabase { get; private set; } = string.Empty;
    internal bool NewDatabaseRefusedBefore { get; private set; }
    internal string PoliciesBeforeUpgrade { get; private set; } = string.Empty;
    internal string PoliciesAfterUpgrade { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        NewDatabase = (await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "stop_discrepancy_new")).MigratorConnectionString;
        try
        {
            await VerifyAsync();
        }
        catch (InvalidOperationException)
        {
            NewDatabaseRefusedBefore = true;
        }

        await MigrateAsync(NewDatabase);
        await SeedAsync(NewDatabase);

        var upgraded = (await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "stop_discrepancy_upgrade")).MigratorConnectionString;
        foreach (var table in Tables)
            await NpgsqlTestCommands.ExecuteAsync(upgraded, ShareRlsPolicy.BuildPolicySql(table, governingScope: null));
        PoliciesBeforeUpgrade = await NpgsqlTestCommands.ScalarAsync<string>(upgraded, PolicyIds);
        await MigrateAsync(upgraded);
        PoliciesAfterUpgrade = await NpgsqlTestCommands.ScalarAsync<string>(upgraded, PolicyIds);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>The check an older version, which has the two tables in its model, runs when it starts.</summary>
    internal async Task VerifyAsync()
    {
        await using var connection = new NpgsqlConnection(NewDatabase);
        await DatabaseInitializationExtensions.VerifyRlsAsync(connection, Tables, "nocturne_migrator", NullLogger.Instance);
    }

    private static async Task SeedAsync(string migrator)
    {
        await NpgsqlTestCommands.SeedTenantAsync(migrator, Tenant, "stop-discrepancy", "discrepancy");
        foreach (var age in new[] { "1 hour", "3 days" })
        {
            var id = Guid.NewGuid();
            await NpgsqlTestCommands.ExecuteAsTenantAsync(migrator, Tenant, $"""
                INSERT INTO discrepancy_analyses (id, tenant_id, correlation_id, analysis_timestamp, request_method, request_path,
                    overall_match, status_code_match, body_match, total_processing_time_ms, summary, critical_discrepancy_count,
                    major_discrepancy_count, minor_discrepancy_count, nightscout_missing, nocturne_missing)
                VALUES ('{id}', '{Tenant}', 't', now() - interval '{age}', 'GET', '/', 0, true, true, 0, '', 0, 0, 0, false, false);
                INSERT INTO discrepancy_details (id, tenant_id, analysis_id, discrepancy_type, severity, field, nightscout_value,
                    nocturne_value, description, recorded_at)
                VALUES (gen_random_uuid(), '{Tenant}', '{id}', 0, 0, 'f', '', '', '', now() - interval '{age}');
                """);
        }
    }

    private static async Task MigrateAsync(string migrator)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator));
        await context.GetService<IMigrator>().MigrateAsync();
    }
}

/// <summary>
/// After the migration an older version still passes its row level security check at startup, on a
/// new database and on an upgraded one.
/// </summary>
[Trait("Category", "Integration")]
public class StopMappingDiscrepancyTablesTests(StopMappingDiscrepancyTablesFixture fixture)
    : IClassFixture<StopMappingDiscrepancyTablesFixture>
{
    [Fact]
    public async Task A_new_database_passes_the_check_of_a_version_that_maps_the_tables()
    {
        fixture.NewDatabaseRefusedBefore.Should().BeTrue("no migration before made the share policy");

        var verify = fixture.VerifyAsync;
        await verify.Should().NotThrowAsync();
    }

    [Fact]
    public void The_policies_an_older_version_made_are_left_alone()
    {
        fixture.PoliciesBeforeUpgrade.Should().Contain(",", "both tables have the policy");
        fixture.PoliciesAfterUpgrade.Should().Be(fixture.PoliciesBeforeUpgrade);
    }

    [Theory]
    [InlineData(null, null, 2)]
    [InlineData("app.history_clamped", "true", 1)]
    [InlineData("app.is_share", "true", 0)]
    public async Task The_policy_it_makes_hides_the_rows_from_shares_and_clamps_the_rest(
        string? setting, string? value, long visible)
    {
        await using var connection = new NpgsqlConnection(fixture.NewDatabase);
        await connection.OpenAsync();
        foreach (var (name, content) in new (string?, string?)[] { ("app.current_tenant_id", StopMappingDiscrepancyTablesFixture.Tenant.ToString()), (setting, value) })
        {
            if (name is null)
                continue;
            await using var set = new NpgsqlCommand("SELECT set_config(@name, @value, false)", connection);
            set.Parameters.AddWithValue("name", name);
            set.Parameters.AddWithValue("value", content!);
            await set.ExecuteNonQueryAsync();
        }

        foreach (var table in StopMappingDiscrepancyTablesFixture.Tables)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
            (await count.ExecuteScalarAsync()).Should().Be(visible, table);
        }
    }
}
