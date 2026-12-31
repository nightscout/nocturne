using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// How much <see cref="RawMmolProfileDetector"/> reads for a tenant with a long history under one profile name.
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
        var tenant = await HistoryAsync(Documents, isf, key);

        await AssertAFewPassesAsync(tenant, Documents, "SELECT 1", $"{history}, on statistics from before the history");
    }

    [Theory]
    [InlineData(DataSources.GlookoConnector, "legacy_id")]
    [InlineData(DataSources.GlookoConnector, "correlation_id")]
    [InlineData(DataSources.ManualEntry, "correlation_id")]
    public async Task ALongHistoryOfGlooko_IsReadInAFewPasses(string source, string key)
    {
        await using var migrator = new NpgsqlConnection(database.MigratorConnectionString);
        await migrator.OpenAsync();
        var tenant = await SeedAsync(migrator, Documents, "'Default'", """[{"Value":12}]""", key, source, "mg/dL");

        await AssertAFewPassesAsync(tenant, Documents, "SELECT 1", $"the settings of {source}, on statistics from before the history");
    }

    /// <summary>The least <c>work_mem</c> stands for a history far longer than the test's.</summary>
    [Theory]
    [InlineData("legacy_id")]
    [InlineData("correlation_id")]
    public async Task AHistoryTooLongForTheDefaultHashMemory_IsReadInAFewPasses(string key)
    {
        const int documents = 4 * Documents;
        var tenant = await HistoryAsync(documents, """[{"Value":12}]""", key);
        await using (var migrator = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await migrator.OpenAsync();
            await ExecuteAsync(migrator, string.Concat(Tables.Select(t => $"ANALYZE {t};")));
        }

        await AssertAFewPassesAsync(tenant, documents, "SET work_mem = '64kB'", "on statistics that know the history");
    }

    private async Task<Guid> HistoryAsync(int documents, string isf, string key)
    {
        await using var migrator = new NpgsqlConnection(database.MigratorConnectionString);
        await migrator.OpenAsync();
        return await SeedAsync(migrator, documents, "'Default'", isf, key);
    }

    private async Task AssertAFewPassesAsync(Guid tenant, int documents, string setting, string because)
    {
        await using var conn = new NpgsqlConnection(database.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        await ExecuteAsync(conn, setting);
        var explained = new ExplainEachRead();
        await using var db = TestContexts.ContextOver(conn, tenant, explained);
        (await new RawMmolProfileDetector(new TestNocturneDbContextFactory(db)).DetectAsync()).Should().BeEmpty();

        var plan = explained.Plans.Should().ContainSingle().Subject;
        plan.RowsHandled().Should().BeLessThan(100 * documents, $"{because}, and one pass per row is {documents} passes: {plan}");
    }

    /// <summary>Explains a read where it is sent, so under the settings of its transaction.</summary>
    private sealed class ExplainEachRead : DbCommandInterceptor
    {
        public List<JsonElement> Plans { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Plans.Add(await QueryPlans.ExplainAnalyzeAsync((NpgsqlConnection)command.Connection!, (NpgsqlCommand)command));
            return result;
        }
    }

    /// <summary>A tenant with <paramref name="documents"/> uploads, each a store of its own.</summary>
    private static async Task<Guid> SeedAsync(
        NpgsqlConnection conn, int documents, string profile, string isf, string key = "legacy_id",
        string? source = null, string units = "mmol")
    {
        var tenant = Guid.NewGuid();
        await conn.SeedTenantAsync(tenant, $"plan-{tenant:N}", "raw-mmol-detector-plan-test");
        await conn.PinTenantAsync(tenant);
        var store = key == "legacy_id" ? "'document-' || g, NULL::uuid" : "NULL, md5(@tenant::text || g)::uuid";
        var row = $"gen_random_uuid(), @tenant, now() - make_interval(hours => g), {store}, {profile}, now(), now(), @source::text";
        const string columns = "id, tenant_id, timestamp, legacy_id, correlation_id, profile_name, sys_created_at, sys_updated_at, data_source";
        await ExecuteAsync(conn, $$"""
            INSERT INTO therapy_settings ({{columns}}, units, dia, delay, is_default, is_externally_managed)
            SELECT {{row}}, @units, 4, 0, false, false FROM generate_series(1, {{documents}}) g;
            INSERT INTO target_range_schedules ({{columns}}, entries_json)
            SELECT {{row}}, '[{"Low":90,"High":140}]' FROM generate_series(1, {{documents}}) g;
            INSERT INTO sensitivity_schedules ({{columns}}, entries_json)
            SELECT {{row}}, '{{isf}}' FROM generate_series(1, {{documents}}) g;
            """, new NpgsqlParameter("tenant", tenant), new NpgsqlParameter("units", units),
            new NpgsqlParameter("source", (object?)source ?? DBNull.Value) { NpgsqlDbType = NpgsqlDbType.Text });
        return tenant;
    }

    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql, params NpgsqlParameter[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        await cmd.ExecuteNonQueryAsync();
    }
}
