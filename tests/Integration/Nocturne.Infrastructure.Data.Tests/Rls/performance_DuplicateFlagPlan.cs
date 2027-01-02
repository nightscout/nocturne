// Target project: tests/Integration/Nocturne.Infrastructure.Data.Tests (place in Rls/, collection "RLS completeness")
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The flag update of a source delete is costed per row as a run of its EXISTS. For a chunk of ids that puts its cost
/// over the JIT thresholds and hides what the row lookup costs, so PostgreSQL compiles it every time and may walk every
/// reading of the tenant for each chunk.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class AuditPerformanceDuplicateFlagPlanTests(RlsCompletenessFixture fx)
{
    private const int Groups = DuplicateGroupPrimaries.RepickChunkSize;

    /// <summary>PostgreSQL's default jit_above_cost.</summary>
    private const double JitAboveCost = 100_000;

    [Fact]
    public async Task DeletingASource_DerivesTheFlagsOfAChunkWithinTheCostOfItsRowLookups()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var costs = new FlagUpdateCosts();
        await using var ctx = TestContexts.ContextOver(conn, tenant, costs);

        await ctx.AuditedSoftDeleteAsync(
            ctx.SensorGlucose.Selected(RecordSelector.ForSource("source-a")), SystemAuditContext.ForService("test"), "data_source=source-a");

        costs.Seen.Should().NotBeEmpty("the delete promotes each copy and derives its flag");
        costs.Seen.Should().OnlyContain(cost => cost < JitAboveCost);
    }

    private async Task SeedAsync(Guid tenant)
    {
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenant, $"flagplan-{tenant:N}", "flag-plan-test");
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH g AS MATERIALIZED (
                SELECT gen_random_uuid() AS canonical, gen_random_uuid() AS a, gen_random_uuid() AS b,
                       date_trunc('minute', now()) - make_interval(mins => i) AS ts
                FROM generate_series(1, @groups) i
            ), glucose AS (
                INSERT INTO sensor_glucose (id, tenant_id, timestamp, mgdl, data_source, is_duplicate, deleted_by_user, sys_created_at, sys_updated_at)
                SELECT a, @tid, ts, 100, 'source-a', false, false, now(), now() FROM g
                UNION ALL
                SELECT b, @tid, ts, 101, 'source-b', true, false, now(), now() FROM g
            )
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, data_source, is_primary, source_timestamp, sys_created_at)
            SELECT gen_random_uuid(), @tid, canonical, @type, a, 'source-a', true, (extract(epoch FROM ts) * 1000)::bigint, now() FROM g
            UNION ALL
            SELECT gen_random_uuid(), @tid, canonical, @type, b, 'source-b', false, (extract(epoch FROM ts) * 1000)::bigint, now() FROM g;
            ANALYZE sensor_glucose, linked_records;
            """;
        cmd.Parameters.AddWithValue("tid", tenant);
        cmd.Parameters.AddWithValue("groups", Groups);
        cmd.Parameters.AddWithValue("type", RecordTypeKeys.Key(RecordType.SensorGlucose));
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class FlagUpdateCosts : DbCommandInterceptor
    {
        public List<double> Seen { get; } = [];

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE sensor_glucose") && command.CommandText.Contains("SET is_duplicate"))
            {
                await using var explain = ((NpgsqlCommand)command).Clone();
                explain.CommandText = "EXPLAIN (FORMAT JSON) " + command.CommandText;
                using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync(cancellationToken))!);
                Seen.Add(plan.RootElement[0].GetProperty("Plan").GetProperty("Total Cost").GetDouble());
            }

            return result;
        }
    }
}
