using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The statements a step of the legacy id case backfill sends for one table's window, explained as
/// <c>nocturne_app</c> for their values and as the generic plan: each reads the tenant's rows along
/// <c>ix_&lt;table&gt;_tenant_history</c> and none scans the table. Every table the backfill walks has that index.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class LegacyIdCaseBackfillPlanTests(RlsCompletenessFixture fx)
{
    private const int Rows = 22_000;
    private const int OtherTenants = 4;
    private const string Table = "meter_glucose";

    private const string Columns =
        "(id, tenant_id, timestamp, mgdl, legacy_id, sys_created_at, sys_updated_at)";

    private static readonly string Values =
        "gen_random_uuid(), @tid, now() - make_interval(mins => g), 100, "
        + "CASE WHEN g % 2 = 0 THEN upper(gen_random_uuid()::text) ELSE gen_random_uuid()::text END, "
        + "now() - make_interval(secs => g), now() - make_interval(secs => (g * 7919) % 100000)";

    [Fact]
    public async Task EveryTableTheBackfillWalksHasATenantHistoryIndex()
    {
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await using var ctx = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql(conn).Options);
        var indexes = await conn.QueryAsync(
            "SELECT indexname FROM pg_indexes WHERE schemaname = current_schema()", r => r.GetString(0));

        LegacyIdCaseBackfill.Tables(ctx).Select(t => $"ix_{t.Name}_tenant_history").Should().BeSubsetOf(indexes);
    }

    [Fact]
    public async Task AWindowIsReadAndWrittenThroughTheTenantHistoryIndex()
    {
        var tenant = await SeedAsync();
        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var readers = new QueryPlans.LastReaderCapture();
        var writes = new QueryPlans.NonQueryCapture();
        await using var ctx = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(conn)
            .AddInterceptors(readers, writes)
            .Options)
        { TenantId = tenant };
        var backfill = new LegacyIdCaseBackfill(new TestNocturneDbContextFactory(ctx), 5_000);
        var table = LegacyIdCaseBackfill.Tables(ctx).FindIndex(t => t.Name == Table);

        var first = await backfill.RunAsync(LegacyIdCaseBackfillPosition.Start with { Table = table });
        readers.Commands.Clear();
        writes.Commands.Clear();
        var second = await backfill.RunAsync(first.Next!);

        first.Lowered.Should().BePositive();
        second.Lowered.Should().BePositive();
        second.Next!.Table.Should().Be(table, "the window ends before the table does");
        var window = readers.Commands.Concat(writes.Commands.Where(c => c.CommandText.StartsWith("UPDATE " + Table, StringComparison.Ordinal))).ToList();
        window.Should().HaveCount(3, "the window's end, its colliding rows and its update");
        foreach (var command in window)
            await AssertReadsTenantHistoryAsync(tenant, command);
    }

    private async Task AssertReadsTenantHistoryAsync(Guid tenant, NpgsqlCommand command)
    {
        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        foreach (var plan in new[] { await QueryPlans.ExplainAsync(conn, command), await QueryPlans.ExplainGenericAsync(conn, Typed(command)) })
        {
            plan.Descendants("Node Type").Should().NotContain("Seq Scan", $"{command.CommandText}; plan: {plan}");
            plan.Descendants("Index Name").Should().Contain($"ix_{Table}_tenant_history", $"{command.CommandText}; plan: {plan}");
        }
    }

    /// <summary><paramref name="command"/> with each parameter's PostgreSQL type named, as a generic plan needs.</summary>
    private static NpgsqlCommand Typed(NpgsqlCommand command)
    {
        var copy = new NpgsqlCommand(command.CommandText);
        foreach (NpgsqlParameter p in command.Parameters)
        {
            var typed = p.Clone();
            typed.DataTypeName ??= p.Value switch
            {
                Guid => "uuid",
                DateTime => "timestamp with time zone",
                int => "integer",
                string => "text",
                _ => throw new InvalidOperationException($"No type for {p.ParameterName}."),
            };
            copy.Parameters.Add(typed);
        }

        return copy;
    }

    private async Task<Guid> SeedAsync()
    {
        for (var i = 0; i < OtherTenants; i++)
            await PlanTestSupport.SeedAsync(fx, Guid.NewGuid(), Table, Columns, Values, Rows);

        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(fx, tenant, Table, Columns, Values, Rows);
        return tenant;
    }
}
