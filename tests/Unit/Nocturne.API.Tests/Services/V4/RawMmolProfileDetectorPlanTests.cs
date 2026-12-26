using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Services.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// How much <see cref="RawMmolProfileDetector"/> reads for a tenant with a long history under one profile name, on
/// statistics from before that history, which say that a tenant and a profile name have few rows together.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RawMmolProfileDetectorPlanTests(RawMmolProfileDetectorPlanTests.Database database)
    : IClassFixture<RawMmolProfileDetectorPlanTests.Database>
{
    private const int Documents = 2_000;

    public sealed class Database() : MigratedDatabase("raw_mmol_detector_plan")
    {
        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            await using var conn = new NpgsqlConnection(MigratorConnectionString);
            await conn.OpenAsync();
            await ExecuteAsync(conn, string.Concat(Tables.Select(t => $"ALTER TABLE {t} SET (autovacuum_enabled = false);")));
            for (var other = 0; other < 50; other++)
                await SeedAsync(conn, 20, "'Profile ' || g % 5", """[{"Value":40}]""");
            await ExecuteAsync(conn, string.Concat(Tables.Select(t => $"ANALYZE {t};")));
        }
    }

    private static readonly string[] Tables = ["therapy_settings", "target_range_schedules", "sensitivity_schedules"];

    [Theory]
    [InlineData("values in mg/dL", """[{"Value":40}]""", "legacy_id")]
    [InlineData("values in mg/dL", """[{"Value":40}]""", "correlation_id")]
    [InlineData("values to compare with the targets of their upload", """[{"Value":12}]""", "legacy_id")]
    [InlineData("values to compare with the targets of their upload", """[{"Value":12}]""", "correlation_id")]
    public async Task ALongHistoryOfOneProfile_IsReadInAFewPasses(string history, string isf, string key)
    {
        Guid tenant;
        await using (var migrator = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await migrator.OpenAsync();
            tenant = await SeedAsync(migrator, Documents, "'Default'", isf, key);
        }

        await using var conn = new NpgsqlConnection(database.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var db = TestContexts.ContextOver(conn, tenant, capture);
        (await new RawMmolProfileDetector(new TestNocturneDbContextFactory(db)).DetectAsync()).Should().BeEmpty();

        var plan = await QueryPlans.ExplainAnalyzeAsync(conn, capture.Commands.Should().ContainSingle().Subject);

        RowsHandled(plan).Should().BeLessThan(100 * Documents, $"{history}, and one pass per row is {Documents} passes: {plan}");
    }

    /// <summary>The rows every node of the plan returned or filtered out, over all of its loops.</summary>
    private static double RowsHandled(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => element.EnumerateArray().Sum(RowsHandled),
        JsonValueKind.Object => element.EnumerateObject().Sum(p => RowsHandled(p.Value))
            + Number(element, "Actual Loops") * (Number(element, "Actual Rows")
                + Number(element, "Rows Removed by Filter") + Number(element, "Rows Removed by Index Recheck")),
        _ => 0,
    };

    private static double Number(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) ? value.GetDouble() : 0;

    /// <summary>A tenant with <paramref name="documents"/> uploads in mmol/L, each a store of its own.</summary>
    private static async Task<Guid> SeedAsync(
        NpgsqlConnection conn, int documents, string profile, string isf, string key = "legacy_id")
    {
        var tenant = Guid.NewGuid();
        await conn.SeedTenantAsync(tenant, $"plan-{tenant:N}", "raw-mmol-detector-plan-test");
        await conn.PinTenantAsync(tenant);
        var store = key == "legacy_id" ? "'document-' || g, NULL::uuid" : "NULL, md5(@tenant::text || g)::uuid";
        var row = $"gen_random_uuid(), @tenant, now() - make_interval(hours => g), {store}, {profile}, now(), now()";
        const string columns = "id, tenant_id, timestamp, legacy_id, correlation_id, profile_name, sys_created_at, sys_updated_at";
        await ExecuteAsync(conn, $$"""
            INSERT INTO therapy_settings ({{columns}}, units, dia, delay, is_default, is_externally_managed)
            SELECT {{row}}, 'mmol', 4, 0, false, false FROM generate_series(1, {{documents}}) g;
            INSERT INTO target_range_schedules ({{columns}}, entries_json)
            SELECT {{row}}, '[{"Low":90,"High":140}]' FROM generate_series(1, {{documents}}) g;
            INSERT INTO sensitivity_schedules ({{columns}}, entries_json)
            SELECT {{row}}, '{{isf}}' FROM generate_series(1, {{documents}}) g;
            """, new NpgsqlParameter("tenant", tenant));
        return tenant;
    }

    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql, params NpgsqlParameter[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        await cmd.ExecuteNonQueryAsync();
    }
}
