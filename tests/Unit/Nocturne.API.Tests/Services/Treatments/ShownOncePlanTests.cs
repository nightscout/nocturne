using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// The span reads v1 and v3 serve as treatments show each duplicate group once, and read the groups of
/// the copies among their rows in statements of their own, matched as values: no statement they send
/// joins the tenant's links to themselves, which on tables the planner has no statistics for, as after a
/// first import or a restore, it plans as a nested loop over every link of the tenant for every link it
/// holds. The tenant holds <see cref="ShownOncePlanFixture.Groups"/> overrides each recorded twice, and no
/// table it is read from has been analysed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ShownOncePlanTests(ShownOncePlanFixture fixture, ITestOutputHelper output)
    : IClassFixture<ShownOncePlanFixture>
{
    private const int Limit = 100;

    private static readonly LegacyStateSpanTable Overrides =
        LegacyTreatmentTables.StateSpanTableDefinitions.Single(t => t.Category == StateSpanCategory.Override);

    [Fact]
    public Task A_page_of_overrides_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync("page", async ctx =>
        {
            var page = await Overrides.InRangeAsync(null!, ctx, new LegacyTreatmentRange(null, null, Limit, Descending: true), default);

            page.Should().HaveCount(Limit);
            page.Select(r => (StateSpanEntity)r.Record).Count(s => s.IsDuplicate)
                .Should().Be(Limit / ShownOncePlanFixture.LedUnserved, "a copy is shown only where its group's primary is not served");
        });

    [Fact]
    public Task A_history_page_from_the_start_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync("history page", async ctx =>
        {
            var page = await Overrides.ModifiedSinceAsync(ctx, 0, Limit, NullLogger.Instance, default);

            page.Should().HaveCount(Limit);
            page.Select(r => (StateSpanEntity)r.Record).Count(s => s.IsDuplicate)
                .Should().Be(Limit / ShownOncePlanFixture.LedUnserved, "a copy is shown only where its group's primary is not served");
        });

    [Fact]
    public Task The_count_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync("count", async ctx =>
            (await Overrides.CountAsync(null!, ctx, null, null, NullLogger.Instance, default))
                .Should().Be(ShownOncePlanFixture.Groups));

    [Fact]
    public Task The_read_at_instants_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync("instants", async ctx =>
        {
            var spans = await Overrides.AtAsync(ctx, [ShownOncePlanFixture.StartOf(25), ShownOncePlanFixture.StartOf(26)], 10, default);

            spans.Select(r => ((StateSpanEntity)r.Record).LegacyId).Should().BeEquivalentTo(["ov-50", "ov-51"]);
        });

    [Fact]
    public Task The_read_by_treatment_key_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync("keys", async ctx =>
        {
            var spans = await Overrides.LiveByTreatmentKeyAsync(ctx, ["ov-49", "ov-50", "ov-51", "ov-52"], default);

            spans.Select(r => ((StateSpanEntity)r.Record).LegacyId).Should().BeEquivalentTo(["ov-50", "ov-51"]);
        });

    [Fact]
    public Task The_read_by_id_reads_the_links_once_per_query() =>
        EachQueryReadsTheLinksOnceAsync("by id", async ctx =>
        {
            var hiddenCopy = await fixture.IdOfAsync("ov-52");

            (await Overrides.ServedPrimaryIdsAsync(ctx, [hiddenCopy], default))
                .Should().Equal(new Dictionary<Guid, Guid> { [hiddenCopy] = await fixture.IdOfAsync("ov-51") });
        });

    /// <summary>Runs <paramref name="read"/> and explains, as <c>nocturne_app</c>, every query it sends.</summary>
    private async Task EachQueryReadsTheLinksOnceAsync(string name, Func<NocturneDbContext, Task> read)
    {
        await using var conn = new NpgsqlConnection(fixture.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(fixture.Tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, fixture.Tenant, capture);

        await read(ctx);
        capture.Commands.Clear();
        var clock = Stopwatch.StartNew();
        await read(ctx);
        clock.Stop();
        output.WriteLine($"{name}: {clock.Elapsed.TotalMilliseconds:F1} ms");

        capture.Commands.Should().NotBeEmpty();
        foreach (var command in capture.Commands)
        {
            var plan = await QueryPlans.ExplainAsync(conn, command);
            plan.Descendants("Relation Name").Count(r => r == "linked_records")
                .Should().BeLessThanOrEqualTo(1, $"{command.CommandText}; plan: {plan}");
        }

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the statement timeout is 30 s");
    }
}

/// <summary>
/// A tenant of <see cref="Groups"/> overrides each recorded twice, half an hour apart: a primary and a
/// copy that arrived a minute after it. The primary of every <see cref="LedUnserved"/>th group is a
/// device status's record of the override, which v1 and v3 do not serve as a treatment, so that group
/// is shown through its copy. Group <c>k</c> holds the spans keyed <c>ov-{2k-1}</c>, its primary, and
/// <c>ov-{2k}</c>, its copy; group 1 is the newest. The span and link tables are never analysed.
/// </summary>
public sealed class ShownOncePlanFixture() : MigratedDatabase("shown_once_plan")
{
    public const int Groups = 5_000;
    public const int LedUnserved = 25;

    private static readonly DateTime Now = DateTime.UnixEpoch.AddSeconds((long)(DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds);

    public Guid Tenant { get; } = Guid.NewGuid();

    /// <summary>When the spans of group <paramref name="k"/> start.</summary>
    public static DateTime StartOf(int k) => Now.AddMinutes(-30 * k);

    public async Task<Guid> IdOfAsync(string legacyId)
    {
        await using var conn = new NpgsqlConnection(MigratorConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(Tenant);
        await using var cmd = new NpgsqlCommand("SELECT id FROM state_spans WHERE original_id = @key", conn);
        cmd.Parameters.AddWithValue("key", legacyId);
        return (Guid)(await cmd.ExecuteScalarAsync())!;
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await PlanTestSupport.ForgetStatisticsAsync(this, "linked_records");
        await PlanTestSupport.SeedAsync(
            this, Tenant, "state_spans",
            "(id, tenant_id, category, state, start_timestamp, source, original_id, metadata, is_duplicate, created_at, updated_at, sys_created_at, sys_updated_at)",
            $"""
            gen_random_uuid(), @tid, 'Override', 'Active',
            '{Now:O}'::timestamptz - make_interval(mins => 30 * ((g + 1) / 2)),
            CASE WHEN g % 2 = 0 THEN 'nightscout-connector' ELSE 'loop' END,
            'ov-' || g,
            CASE WHEN g % 2 = 1 AND ((g + 1) / 2) % {LedUnserved} = 0 THEN '{"{}"}'::jsonb ELSE '{StateSpanMetadataExtensions.TreatmentsCollectionJson}'::jsonb END,
            g % 2 = 0,
            '{Now:O}'::timestamptz - make_interval(mins => 30 * ((g + 1) / 2)) + make_interval(mins => 1 + g % 2),
            '{Now:O}'::timestamptz - make_interval(mins => 30 * ((g + 1) / 2)),
            '{Now:O}'::timestamptz - make_interval(mins => 30 * ((g + 1) / 2)) + make_interval(mins => 1 + g % 2),
            '{Now:O}'::timestamptz - make_interval(mins => 30 * ((g + 1) / 2)) + make_interval(mins => 1 + g % 2)
            """,
            2 * Groups, analysed: false);

        await using var conn = new NpgsqlConnection(MigratorConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(Tenant);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
            SELECT gen_random_uuid(), @tid,
                   md5(@tid::text || ((substr(s.original_id, 4)::int + 1) / 2)::text)::uuid,
                   'statespan', s.id, (extract(epoch FROM s.start_timestamp) * 1000)::bigint, s.source, NOT s.is_duplicate, now()
            FROM state_spans s WHERE s.tenant_id = @tid
            """,
            conn);
        cmd.Parameters.AddWithValue("tid", Tenant);
        await cmd.ExecuteNonQueryAsync();
    }
}
