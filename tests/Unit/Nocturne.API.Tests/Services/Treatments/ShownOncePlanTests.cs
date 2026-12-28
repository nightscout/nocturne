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

            (await Overrides.ReachedAsync(ctx, [hiddenCopy], default))
                .ToDictionary(reached => reached.Key, reached => reached.Value.Id)
                .Should().Equal(new Dictionary<Guid, Guid> { [hiddenCopy] = await fixture.IdOfAsync("ov-51") });
        });

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public Task Every_page_of_the_shapes_is_the_start_of_the_whole_window(bool descending, bool includeDeleted, bool windowed) =>
        ReadShapesAsync(async ctx =>
    {
        DateTime? to = windowed ? ShownOncePlanFixture.ShapeAt(150) : null;
        async Task<List<string?>> PageAsync(int limit) =>
            [.. (await Overrides.InRangeAsync(null!, ctx, new LegacyTreatmentRange(null, to, limit, descending, includeDeleted), default))
                .Select(r => ((StateSpanEntity)r.Record).LegacyId)];

        var whole = await PageAsync(1000);

        List<string> oldestFirst = ["f3", "h20", "h30", "k1", "g2", .. includeDeleted ? ["d1"] : Array.Empty<string>(), "d2", "x80a", "c2", "x80b", "b1", "a", .. windowed ? Array.Empty<string>() : ["e1"]];
        whole.Should().Equal(descending
            ? [.. oldestFirst.GroupBy(ShownOncePlanFixture.StartOfShape).Reverse().SelectMany(tied => tied)]
            : oldestFirst);
        for (var limit = 1; limit <= whole.Count; limit++)
            (await PageAsync(limit)).Should().Equal(whole.Take(limit), $"a page of {limit}");
    });

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public Task Every_history_page_of_the_shapes_is_the_whole_read_to_the_end_of_its_millisecond(int afterMillisecond) =>
        ReadShapesAsync(async ctx =>
    {
        var cursor = afterMillisecond < 0 ? 0 : ShownOncePlanFixture.ShapesUpdated.AddMilliseconds(afterMillisecond).ToMills();
        async Task<List<StateSpanEntity>> PageAsync(int limit) =>
            [.. (await Overrides.ModifiedSinceAsync(ctx, cursor, limit, NullLogger.Instance, default)).Select(r => (StateSpanEntity)r.Record)];

        var whole = await PageAsync(1000);

        string[] fromTheStart = ["a", "c2", "b1", "x80a", "d2", "d1", "k", "f3", "k1", "g2", "h30", "e1", "x80b", "h20"];
        whole.Select(s => s.LegacyId).Should().Equal(afterMillisecond < 0 ? fromTheStart : fromTheStart[2..]);
        for (var limit = 1; limit <= whole.Count; limit++)
        {
            var lastMillisecond = whole[limit - 1].SysUpdatedAt.ToMills();
            (await PageAsync(limit)).Select(s => s.LegacyId).Should().Equal(
                whole.TakeWhile((s, i) => i < limit || s.SysUpdatedAt.ToMills() == lastMillisecond).Select(s => s.LegacyId),
                $"a page of {limit} ends at the end of its last row's millisecond");
        }
    });

    [Fact]
    public Task The_shapes_count_each_group_once() =>
        ReadShapesAsync(async ctx =>
            (await Overrides.CountAsync(null!, ctx, null, null, NullLogger.Instance, default)).Should().Be(12));

    [Fact]
    public async Task A_page_of_overrides_is_the_start_of_the_whole_read()
    {
        await using var conn = new NpgsqlConnection(fixture.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(fixture.Tenant);
        await using var ctx = TestContexts.ContextOver(conn, fixture.Tenant);

        foreach (var descending in new[] { true, false })
        {
            var whole = await Overrides.InRangeAsync(null!, ctx, new LegacyTreatmentRange(null, null, 2 * ShownOncePlanFixture.Groups, descending), default);
            whole.Should().HaveCount(ShownOncePlanFixture.Groups);
            var page = await Overrides.InRangeAsync(null!, ctx, new LegacyTreatmentRange(null, null, Limit, descending), default);
            page.Select(r => r.Id).Should().Equal(whole.Take(Limit).Select(r => r.Id));
        }

        var history = await Overrides.ModifiedSinceAsync(ctx, 0, 2 * ShownOncePlanFixture.Groups, NullLogger.Instance, default);
        history.Should().HaveCount(ShownOncePlanFixture.Groups);
        (await Overrides.ModifiedSinceAsync(ctx, 0, Limit, NullLogger.Instance, default)).Select(r => r.Id)
            .Should().Equal(history.Take(Limit).Select(r => r.Id));
    }

    private async Task ReadShapesAsync(Func<NocturneDbContext, Task> read)
    {
        await using var conn = new NpgsqlConnection(fixture.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(fixture.ShapesTenant);
        await using var ctx = TestContexts.ContextOver(conn, fixture.ShapesTenant);
        await read(ctx);
    }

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

    /// <summary>
    /// A tenant holding one span or duplicate group of each shape a page has to cut exactly (<see cref="Shapes"/>),
    /// keyed by the span's legacy id.
    /// </summary>
    public Guid ShapesTenant { get; } = Guid.NewGuid();

    /// <summary>The stamp the shapes' updates are counted from, in microseconds (<see cref="Shape.Updated"/>).</summary>
    public static DateTime ShapesUpdated { get; } = Now.AddDays(-1);

    /// <summary>When a shape starts, given in minutes after <see cref="ShapesUpdated"/>.</summary>
    public static DateTime ShapeAt(int minutes) => ShapesUpdated.AddMinutes(minutes);

    public static int StartOfShape(string key) => Shapes.Single(s => s.Key == key).Start;

    /// <summary>
    /// One span: its id's last digits, start and arrival in minutes, update stamp in microseconds, whether this
    /// table serves it, whether it is a copy, whether it is deleted, and the group it is linked into, if any.
    /// </summary>
    public sealed record Shape(
        string Key, int Id, int Start, int Arrived, int Updated, bool Served = true, bool Copy = false,
        bool Deleted = false, string? Group = null);

    /// <summary>
    /// <c>b</c> is shown through its served primary and ties its copy on the start; <c>c</c> is led by a span
    /// the table does not serve and shown through its copy, which ties two plain spans on the start; <c>d</c>
    /// lost its primary to a delete and is shown through its copy; <c>e</c> is shown through a primary that
    /// starts outside a window holding its copy; <c>f</c> and <c>g</c> are led by unserved spans and shown
    /// through the copy that arrived first, which sorts after the other copy in one order and before it in
    /// the other; <c>k</c> holds a deleted copy. The history stamps put a shown copy in the millisecond of a
    /// page's last row, after the row the page is cut at.
    /// </summary>
    public static IReadOnlyList<Shape> Shapes { get; } =
    [
        new("a", 10, 100, 100, 1100),
        new("b1", 21, 90, 90, 3100, Group: "b"),
        new("b2", 20, 90, 91, 6400, Copy: true, Group: "b"),
        new("c1", 31, 80, 80, 9100, Served: false, Group: "c"),
        new("c2", 32, 80, 81, 2200, Copy: true, Group: "c"),
        new("x80a", 30, 80, 80, 3200),
        new("x80b", 33, 80, 80, 8100),
        new("d1", 41, 70, 70, 4100, Deleted: true, Group: "d"),
        new("d2", 42, 70, 71, 3500, Copy: true, Group: "d"),
        new("e1", 51, 200, 60, 7100, Group: "e"),
        new("e2", 52, 60, 61, 5100, Copy: true, Group: "e"),
        new("f1", 61, 50, 50, 9200, Served: false, Group: "f"),
        new("f2", 62, 50, 53, 4300, Copy: true, Group: "f"),
        new("f3", 63, 10, 51, 5900, Copy: true, Group: "f"),
        new("g1", 91, 40, 40, 9300, Served: false, Group: "g"),
        new("g2", 92, 40, 41, 6200, Copy: true, Group: "g"),
        new("g3", 93, 5, 42, 3150, Copy: true, Group: "g"),
        new("k1", 71, 35, 35, 6100, Group: "k"),
        new("k", 70, 35, 36, 5200, Copy: true, Deleted: true, Group: "k"),
        new("h30", 80, 30, 30, 6300),
        new("h20", 81, 20, 20, 8200),
    ];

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

        await SeedShapesAsync();
    }

    private async Task SeedShapesAsync()
    {
        await using var conn = new NpgsqlConnection(MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(ShapesTenant);
        await conn.PinTenantAsync(ShapesTenant);
        foreach (var shape in Shapes)
        {
            await using var cmd = new NpgsqlCommand(
                $"""
                INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, source, original_id, metadata, is_duplicate,
                                         created_at, updated_at, sys_created_at, sys_updated_at, deleted_at)
                VALUES (@id, @tid, 'Override', 'Active', @start, 'loop', @key,
                        CASE WHEN @served THEN '{StateSpanMetadataExtensions.TreatmentsCollectionJson}'::jsonb ELSE '{"{}"}'::jsonb END,
                        @copy, @arrived, @arrived, @arrived, @updated, CASE WHEN @deleted THEN @arrived END);
                INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
                SELECT gen_random_uuid(), @tid, md5(@tid::text || @group)::uuid, 'statespan', @id, 0, 'loop', NOT @copy, now()
                WHERE @group <> '';
                """,
                conn);
            cmd.Parameters.AddWithValue("id", Guid.Parse($"00000000-0000-0000-0000-{shape.Id:D12}"));
            cmd.Parameters.AddWithValue("tid", ShapesTenant);
            cmd.Parameters.AddWithValue("start", ShapeAt(shape.Start));
            cmd.Parameters.AddWithValue("key", shape.Key);
            cmd.Parameters.AddWithValue("served", shape.Served);
            cmd.Parameters.AddWithValue("copy", shape.Copy);
            cmd.Parameters.AddWithValue("arrived", ShapeAt(shape.Arrived));
            cmd.Parameters.AddWithValue("updated", ShapesUpdated.AddTicks(shape.Updated * TimeSpan.TicksPerMicrosecond));
            cmd.Parameters.AddWithValue("deleted", shape.Deleted);
            cmd.Parameters.AddWithValue("group", shape.Group ?? "");
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
