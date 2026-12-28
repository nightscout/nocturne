using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A read that selects whole rows by the ids an inner read finds runs that inner read once
/// (<see cref="ArrayFilterPlans"/>), with and without statistics. The statement the repository sends is captured
/// and run again as <c>nocturne_app</c>, for its loops.
/// </summary>
[Trait("Category", "Integration")]
public class InnerReadOncePlanTests(SourceDeletePlanTests.NeverAnalysedDatabase db)
    : IClassFixture<SourceDeletePlanTests.NeverAnalysedDatabase>
{
    private const int Rows = 800;
    private const int Times = 100;

    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime[] After = [.. Enumerable.Range(0, Times).Select(i => Start.AddMinutes(5 * i))];
    private static readonly Guid[] LeftOut = [.. Enumerable.Range(0, Times).Select(_ => Guid.CreateVersion7())];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheFirstDeliveringSnapshotAfterEachTime(bool analysed) => ReadsOnceAsync(
        "pump_snapshots",
        "(id, tenant_id, timestamp, suspended, sys_created_at, sys_updated_at)",
        "gen_random_uuid(), @tid, '2026-01-01Z'::timestamptz + make_interval(mins => 5 * g), false, now(), now()",
        analysed, "Limit", Times,
        async factory => (await new PumpSnapshotRepository(factory, new SystemAuditContext(), NullLogger<PumpSnapshotRepository>.Instance)
            .GetFirstDeliveringAfterAsync(After, LeftOut)).Count);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheFirstKeyedEventAfterEachTime(bool analysed) => ReadsOnceAsync(
        "device_events",
        "(id, tenant_id, timestamp, event_type, legacy_id, sys_created_at, sys_updated_at)",
        "gen_random_uuid(), @tid, '2026-01-01Z'::timestamptz + make_interval(mins => 5 * g), 'PumpResume', 'event-' || g, now(), now()",
        analysed, "Limit", Times,
        async factory => (await new DeviceEventRepository(
                factory, Mock.Of<IDuplicateLinker>(), new SystemAuditContext(), NullLogger<DeviceEventRepository>.Instance)
            .GetFirstKeyedAfterAsync(DeviceEventType.PumpResume, After, LeftOut)).Count);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheFirstSuspensionAfterEachTime(bool analysed) => ReadsOnceAsync(
        "state_spans", SpanColumns, Suspensions(minutes: 4), analysed, "Limit", Times,
        async factory => (await Spans(factory).GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, [], [], After)).Count);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheFirstOverlappingSuspension(bool analysed) => ReadsOnceAsync(
        "state_spans", SpanColumns, Suspensions(minutes: 6), analysed, "WindowAgg", 1,
        async factory => await Spans(factory).GetFirstOverlappingPumpSuspensionAsync() is null ? 0 : 1);

    private const string SpanColumns =
        "(id, tenant_id, category, state, start_timestamp, end_timestamp, original_id, created_at, updated_at)";

    private static string Suspensions(int minutes) =>
        "gen_random_uuid(), @tid, 'PumpMode', 'Suspended', '2026-01-01Z'::timestamptz + make_interval(mins => 5 * g), "
        + $"'2026-01-01Z'::timestamptz + make_interval(mins => 5 * g + {minutes}), '{PumpSuspensionSpanKeys.StatusPrefix}' || g, now(), now()";

    private static StateSpanRepository Spans(INocturneDbContextFactory factory) =>
        new(factory, Mock.Of<IDuplicateLinker>(), new SystemAuditContext(), NullLogger<StateSpanRepository>.Instance);

    /// <param name="node">A node of the inner read, which runs <paramref name="loops"/> times when that read runs once.</param>
    private async Task ReadsOnceAsync(
        string table, string columns, string values, bool analysed, string node, int loops,
        Func<INocturneDbContextFactory, Task<int>> read)
    {
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(db, tenant, table, columns, values, Rows, analysed);
        await using var conn = await db.OpenAppConnectionAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        (await read(new TestNocturneDbContextFactory(ctx))).Should().Be(loops, "each time asked finds its own row");

        var statement = capture.Commands.Single(c => c.CommandText.Contains($"FROM {table}", StringComparison.Ordinal));
        var plan = await QueryPlans.ExplainAnalyzeAsync(conn, statement);

        var ran = Nodes(plan).Where(n => n.GetProperty("Node Type").GetString() == node)
            .Select(n => n.GetProperty("Actual Loops").GetInt32()).ToList();
        ran.Should().Contain(loops, plan.ToString()).And.OnlyContain(l => l <= loops, plan.ToString());
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Nodes),
        JsonValueKind.Object => (element.TryGetProperty("Node Type", out _) ? [element] : Enumerable.Empty<JsonElement>())
            .Concat(element.EnumerateObject().SelectMany(p => Nodes(p.Value))),
        _ => [],
    };
}
