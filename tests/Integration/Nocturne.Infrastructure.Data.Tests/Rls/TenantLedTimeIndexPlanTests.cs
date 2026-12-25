using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The reads of state spans, profile schedules and basal injections of a tenant whose rows are all older than those of
/// four other tenants. An index that does not lead with the tenant would be walked past the others' rows. The queries
/// the repositories send are captured and explained as <c>nocturne_app</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TenantLedTimeIndexPlanTests(TenantLedTimeIndexPlanTests.Seeded db)
    : IClassFixture<TenantLedTimeIndexPlanTests.Seeded>
{
    private const string Source = "loop";

    public sealed class Seeded() : MigratedDatabase("tenant_led_time_indexes")
    {
        public const int Rows = 20_000;

        /// <summary>How long before now the newest row of <see cref="Tenant"/> is.</summary>
        public const int DaysAgo = 60;

        public Guid Tenant { get; } = Guid.NewGuid();

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            await using var conn = new NpgsqlConnection(MigratorConnectionString);
            await conn.OpenAsync();
            foreach (var (tenant, daysAgo) in Enumerable.Range(0, 4).Select(_ => (Guid.NewGuid(), 0)).Append((Tenant, DaysAgo)))
            {
                await conn.SeedTenantAsync(tenant, $"plan-{tenant:N}", "plan-test");
                await conn.PinTenantAsync(tenant);
                var start = $"now() - interval '{daysAgo} days' - make_interval(mins => g)";
                await using var insert = new NpgsqlCommand($"""
                    INSERT INTO state_spans
                        (id, tenant_id, category, state, start_timestamp, end_timestamp, source, is_duplicate, deleted_at, created_at, updated_at)
                    SELECT gen_random_uuid(), @tid,
                           (ARRAY['PumpMode','PumpConnectivity','Override','Profile','Exercise','TemporaryTarget'])[1 + g % 6], 's', {start},
                           CASE WHEN g % 500 <> 0 THEN {start} + interval '5 minutes' END, '{Source}', g % 20 = 0,
                           CASE WHEN g % 25 = 0 THEN now() END, now(), now()
                    FROM generate_series(1, {Rows}) g;
                    INSERT INTO basal_injections (id, tenant_id, timestamp, units, data_source, sys_created_at, sys_updated_at)
                    SELECT gen_random_uuid(), @tid, {start}, 1, '{Source}', now(), now() FROM generate_series(1, {Rows}) g;
                    INSERT INTO basal_schedules (id, tenant_id, timestamp, profile_name, entries_json, sys_created_at, sys_updated_at)
                    SELECT gen_random_uuid(), @tid, {start}, 'Profile ' || g % 5, '[]', now(), now() FROM generate_series(1, {Rows}) g;
                    """, conn);
                insert.Parameters.AddWithValue("tid", tenant);
                await insert.ExecuteNonQueryAsync();
            }

            await using var analyze = new NpgsqlCommand("ANALYZE state_spans; ANALYZE basal_injections; ANALYZE basal_schedules", conn);
            await analyze.ExecuteNonQueryAsync();
        }
    }

    private static readonly DateTime At = DateTime.UtcNow.AddDays(-Seeded.DaysAgo - 2);

    public static TheoryData<string, string> SpanReads => new()
    {
        { "the newest span of a category", "ix_state_spans_tenant_category_start" },
        { "every copy of a category in a window", "ix_state_spans_tenant_category_start" },
        { "the spans of every category in a window, deleted and duplicate", "ix_state_spans_tenant_start_timestamp" },
        { "the spans still running", "ix_state_spans_tenant_category_open" },
    };

    [Theory]
    [MemberData(nameof(SpanReads))]
    public async Task A_read_of_a_tenants_spans_walks_an_index_of_that_tenant(string read, string index)
    {
        var plans = await PlansAsync(async contexts =>
        {
            var spans = new StateSpanRepository(
                contexts, new Mock<IDuplicateLinker>().Object, new TestAuditActor(), NullLogger<StateSpanRepository>.Instance);
            await (read switch
            {
                "the newest span of a category" => spans.GetActiveAtAsync(StateSpanCategory.Exercise, null, At),
                "every copy of a category in a window" => spans.GetAllCopiesAsync(StateSpanCategory.Override, At.AddHours(-6), At),
                "the spans still running" => spans.GetByCategories([StateSpanCategory.PumpConnectivity], At, At.AddHours(1)),
                _ => EverySpanAsync(contexts),
            });
        });

        plans.SelectMany(p => p.Descendants("Index Name")).Should().Contain(index, string.Join("; ", plans));
        AssertOnlyTenantIndexes(plans, "state_spans");
    }

    private static async Task EverySpanAsync(INocturneDbContextFactory contexts)
    {
        await using var ctx = await contexts.CreateAsync();
        (await ctx.StateSpans.IncludingDeleted().AsNoTracking()
            .Where(s => s.StartTimestamp >= At.AddHours(-1) && s.StartTimestamp <= At).ToListAsync()).Should().NotBeEmpty();
    }

    [Fact]
    public async Task The_newest_basal_schedules_of_any_profile_are_read_off_the_tenants_time_index()
    {
        var plans = await PlansAsync(async contexts =>
            (await new BasalScheduleRepository(contexts, new TestAuditActor(), NullLogger<BasalScheduleRepository>.Instance)
                .GetAsync(null, null, null, null, 10, 0, descending: true)).Should().HaveCount(10));

        plans.SelectMany(p => p.Descendants("Index Name")).Should().Equal("ix_basal_schedules_tenant_timestamp");
    }

    [Fact]
    public async Task The_newest_basal_injections_are_read_off_the_tenants_time_index()
    {
        var plans = await PlansAsync(async contexts =>
        {
            await using var ctx = await contexts.CreateAsync();
            (await ctx.BasalInjections.AsNoTracking().OrderByDescending(e => e.Timestamp).Take(10).ToListAsync()).Should().HaveCount(10);
        });

        plans.SelectMany(p => p.Descendants("Index Name")).Should().Equal("ix_basal_injections_tenant_timestamp");
    }

    private static void AssertOnlyTenantIndexes(IReadOnlyList<JsonElement> plans, string table)
    {
        plans.SelectMany(p => p.Descendants("Node Type")).Should().NotContain("Seq Scan", string.Join("; ", plans));
        plans.SelectMany(p => p.Descendants("Index Name")).Should().OnlyContain(
            name => name.StartsWith($"ix_{table}_tenant_"), "any other index holds the rows of every tenant");
    }

    /// <summary>The plans of what <paramref name="read"/> sends, for its values and as the generic plan.</summary>
    private async Task<IReadOnlyList<JsonElement>> PlansAsync(Func<INocturneDbContextFactory, Task> read)
    {
        await using var conn = new NpgsqlConnection(db.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(db.Tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, db.Tenant, capture);
        await read(new TestNocturneDbContextFactory(ctx));

        var plans = new List<JsonElement>();
        foreach (var command in capture.Commands)
            plans.Add(await QueryPlans.ExplainAsync(conn, command));
        return plans;
    }
}
