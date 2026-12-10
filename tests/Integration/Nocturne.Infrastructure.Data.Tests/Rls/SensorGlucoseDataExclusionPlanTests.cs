using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// <see cref="StatisticsExclusions"/> on PostgreSQL counts the spans started and ended by each reading's time,
/// which SQLite cannot, so these pin that form against the readings each span covers, read as
/// <c>nocturne_app</c> under row level security.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class SensorGlucoseDataExclusionPlanTests(RlsCompletenessFixture fx)
{
    private const int Readings = 5_760;

    private sealed record Span(string Category, string State, DateTime Start, DateTime? End, bool Deleted = false, bool Duplicate = false)
    {
        public bool Covers(DateTime t) =>
            Category == "DataExclusion" && !Deleted && !Duplicate && Start <= t && (End is null || End > t);
    }

    public static TheoryData<string> Layouts => ["mixed", "open only", "open from before", "none"];

    /// <summary>
    /// "mixed" holds a span from before the oldest reading that ends among them, an eight-day span ended ten days ago that
    /// two newer spans overlap, spans that meet end to start, a span inside another that ends before it starts, an open
    /// span, and deleted, duplicate and other-category spans over readings that stay in. "open from before" is one open
    /// span from before the oldest reading. The readings fall on span edges, every five minutes from a whole minute.
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task The_statistics_reads_leave_out_the_readings_under_a_live_span_and_no_others(string layout)
    {
        var anchor = Minute(DateTime.UtcNow);
        var tenant = Guid.NewGuid();
        await SeedReadingsAsync(tenant, anchor, everyMinutes: 5, rows: Readings);
        var spans = Layout(layout, anchor);
        await SeedSpansAsync(tenant, spans);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        await using var ctx = Context(conn, tenant);

        var times = Enumerable.Range(1, Readings).Select(g => anchor.AddMinutes(-5 * g)).ToList();
        var expected = times.Count(t => !spans.Any(s => s.Covers(t)));

        var read = await Repository(ctx).GetForAnalyticsAsync(
            anchor.AddDays(-30), anchor.AddMinutes(1), null, null, limit: Readings * 2);
        var counts = await Repository(ctx).CountByPatientDeviceAsync(anchor.AddDays(-30), anchor.AddMinutes(1));
        var lookedUp = await ctx.SensorGlucose.CountedInStatistics(StatisticsExclusions.Over(ctx.StateSpans)).CountAsync();
        var held = await SpanRepository(ctx).GetDataExclusionsAsync(times[^1], times[0]);
        var heldInMemory = times.Count(t => !held.Any(s => s.StartTimestamp <= t && (s.EndTimestamp is null || s.EndTimestamp > t)));

        read.Should().HaveCount(expected);
        counts.Sum(c => c.Count).Should().Be(expected);
        lookedUp.Should().Be(expected);
        heldInMemory.Should().Be(expected, "posted readings leave out the same spans");
    }

    [Fact]
    public async Task The_readings_statement_reads_no_span()
    {
        var anchor = Minute(DateTime.UtcNow);
        var tenant = Guid.NewGuid();
        await SeedReadingsAsync(tenant, anchor, everyMinutes: 5, rows: 2_000);
        await SeedSpansAsync(tenant, Layout("mixed", anchor));

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = Context(conn, tenant, capture);

        (await Repository(ctx).GetForAnalyticsAsync(anchor.AddDays(-30), anchor, null, null, limit: 50_000))
            .Should().NotBeEmpty();

        var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
        plan.Descendants("Relation Name").Should().Contain("sensor_glucose").And.NotContain("state_spans", plan.ToString());
    }

    private static Span[] Layout(string layout, DateTime anchor) => layout switch
    {
        "mixed" =>
        [
            new("DataExclusion", "SensorError", anchor.AddDays(-25), anchor.AddDays(-19)),
            new("DataExclusion", "SensorError", anchor.AddDays(-18), anchor.AddDays(-10)),
            new("DataExclusion", "CompressionLow", anchor.AddDays(-17), anchor.AddDays(-16)),
            new("DataExclusion", "CompressionLow", anchor.AddDays(-11), anchor.AddDays(-9)),
            new("DataExclusion", "SensorError", anchor.AddDays(-5), anchor.AddDays(-4)),
            new("DataExclusion", "SensorError", anchor.AddDays(-4), anchor.AddDays(-3).AddMinutes(-2)),
            new("DataExclusion", "SensorError", anchor.AddDays(-4).AddHours(-12), anchor.AddDays(-5).AddHours(-12)),
            new("DataExclusion", "SensorError", anchor.AddMinutes(-30), null),
            new("DataExclusion", "SensorError", anchor.AddDays(-8), anchor.AddDays(-7), Deleted: true),
            new("DataExclusion", "SensorError", anchor.AddDays(-7), anchor.AddDays(-6), Duplicate: true),
            new("TempBasal", "Active", anchor.AddDays(-6), anchor.AddDays(-5)),
        ],
        "open only" => [new("DataExclusion", "SensorError", anchor.AddDays(-1).AddMinutes(-3), null)],
        "open from before" => [new("DataExclusion", "SensorError", anchor.AddDays(-25), null)],
        _ => [],
    };

    private Task SeedReadingsAsync(Guid tenant, DateTime anchor, int everyMinutes, int rows) =>
        PlanTestSupport.SeedAsync(
            fx, tenant, "sensor_glucose",
            "(id, tenant_id, timestamp, mgdl, data_source, device, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, '{anchor:yyyy-MM-dd HH:mm:ss}+00'::timestamptz - make_interval(mins => g * {everyMinutes}), 100 + g % 50, 'xdrip', 'g7', now(), now()",
            rows);

    private async Task SeedSpansAsync(Guid tenant, IEnumerable<Span> spans)
    {
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        foreach (var span in spans)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, end_timestamp, deleted_at, is_duplicate)
                VALUES (gen_random_uuid(), @tid, @category, @state, @start, @end, CASE WHEN @deleted THEN now() END, @duplicate)
                """,
                ("tid", tenant), ("category", span.Category), ("state", span.State), ("start", span.Start),
                ("end", (object?)span.End ?? DBNull.Value), ("deleted", span.Deleted), ("duplicate", span.Duplicate));
        }
    }

    private static NocturneDbContext Context(Npgsql.NpgsqlConnection conn, Guid tenant, QueryPlans.LastReaderCapture? capture = null)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql(conn);
        if (capture is not null)
            options.AddInterceptors(capture);
        return new NocturneDbContext(options.Options) { TenantId = tenant };
    }

    private static SensorGlucoseRepository Repository(NocturneDbContext ctx) =>
        new(
            new TestNocturneDbContextFactory(ctx),
            new Mock<IDuplicateLinker>().Object,
            new Mock<IAuditContext>().Object,
            NullLogger<SensorGlucoseRepository>.Instance);

    private static StateSpanRepository SpanRepository(NocturneDbContext ctx) =>
        new(
            new TestNocturneDbContextFactory(ctx),
            new Mock<IDuplicateLinker>().Object,
            new Mock<IAuditContext>().Object,
            NullLogger<StateSpanRepository>.Instance);

    private static DateTime Minute(DateTime at) =>
        new(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0, DateTimeKind.Utc);
}
