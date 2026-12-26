using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The searches of the one-off jobs whose filter no index covers, over a history that holds little or nothing of what
/// they look for, as <c>nocturne_app</c>: no statement reads the whole of it.
/// </summary>
[Trait("Category", "Integration")]
public class UnindexedHistorySearchTests(UnindexedHistorySearchTests.Database fx)
    : IClassFixture<UnindexedHistorySearchTests.Database>
{
    /// <summary>Its own, since the rows of other tests change what the planner expects of a bound on a time.</summary>
    public sealed class Database() : MigratedDatabase("unindexed_history");

    private const int Page = 10_000;
    private const int Rows = 2 * Page + 5_000;

    private static readonly DateTime Start = DateTime.UnixEpoch.AddMinutes((long)(DateTime.UtcNow - DateTime.UnixEpoch).TotalMinutes - Rows);

    [Fact]
    public async Task The_search_for_the_first_AAPS_mode_reads_a_history_without_one_a_page_at_a_time()
    {
        var tenant = await SeedPumpHistoryAsync("NULL");
        await using var conn = await PinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();

        (await Repository(conn, tenant, capture).GetFirstAapsModeAsync()).Should().BeNull();

        (await RowsReadAsync(conn, capture, "pump_snapshots"))
            .Should().HaveCount(3).And.OnlyContain(rows => rows <= Page + 1, "a page reads its rows and the one it starts after");
    }

    [Fact]
    public async Task The_first_AAPS_mode_is_found_past_the_first_page_and_past_snapshots_of_one_time()
    {
        // Ten snapshots to a minute, so a page ends inside one minute; the only match is the last by id of the next page's first minute.
        var tenant = await SeedPumpHistoryAsync($"CASE WHEN g IN ({Page + 5}, {Page + 900}) THEN 'Closed Loop' ELSE 'normal' END", "(g + 4) / 10");
        await using var conn = await PinnedAsync(tenant);

        (await Repository(conn, tenant).GetFirstAapsModeAsync()).Should().Be(Start.AddMinutes((Page + 9) / 10));
    }

    [Fact]
    public async Task The_snapshots_stored_since_a_time_are_ranged_by_the_history_index()
    {
        var tenant = await SeedPumpHistoryAsync("NULL");
        await using var conn = await PinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();

        var arrivals = await Repository(conn, tenant, capture)
            .GetArrivalsAsync(DateTime.UnixEpoch, Start.AddMinutes(Rows - 3), 5_000);

        arrivals.Select(a => a.ArrivedAt).Should().Equal(Enumerable.Range(Rows - 2, 3).Select(g => Start.AddMinutes(g)));
        var plan = await QueryPlans.ExplainAnalyzeAsync(conn, capture.Command!);
        plan.Descendants("Index Name").Should().Equal(["ix_pump_snapshots_tenant_history"], plan.ToString());
    }

    [Fact]
    public async Task A_page_of_temp_basals_that_take_no_rate_ends_after_the_rows_it_read()
    {
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(
            fx, tenant, "temp_basals", "(id, tenant_id, start_timestamp, end_timestamp, rate, origin, app, device)",
            $"gen_random_uuid(), @tid, '{Start:O}'::timestamptz + make_interval(mins => g), '{Start:O}'::timestamptz + make_interval(mins => g + 5), 1, 'Algorithm', 'Trio', 'Trio'",
            rows: 5);
        await using var conn = await PinnedAsync(tenant);
        await using var ctx = TestContexts.ContextOver(conn, tenant);
        var ends = new List<DateTime?>();
        (DateTime At, Guid Id)? next = null;

        do
        {
            var page = await AapsScheduledRates.FillRatesPageAsync(
                ctx, tenant, Start, Start.AddDays(1), DateTime.UtcNow.AddDays(1), next, pageSize: 2, default);
            page.Written.Should().Be(0);
            next = page.Next;
            ends.Add(next?.At);
        }
        while (next is not null);

        ends.Should().Equal(Start.AddMinutes(2), Start.AddMinutes(4), null);
    }

    [Fact]
    public async Task The_repick_reads_the_links_of_a_tenant_without_a_relay_a_page_at_a_time()
    {
        const int links = 2 * RelayPrimaryRepick.LinksPerPage + 500;
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(
            fx, tenant, "linked_records",
            "(id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary)",
            $"gen_random_uuid(), @tid, gen_random_uuid(), '{RecordTypeKeys.Key(RecordType.SensorGlucose)}', gen_random_uuid(), g, 'dexcom-connector', true",
            links);
        await using var conn = await PinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);

        (await RelayPrimaryRepick.RunAsync(ctx, new JobCursor(Page: 0), TimeSpan.FromHours(1), [], default)).Next.Should().BeNull();

        capture.Commands.Should().HaveCount(LinkedRecordTypes.TypePhases.Length + 2, "only the type with links has more pages than one");
        (await RowsReadAsync(conn, capture, "linked_records")).Should().OnlyContain(rows => rows <= RelayPrimaryRepick.LinksPerPage);
    }

    /// <summary>One snapshot a minute, or at the minute <paramref name="minute"/> gives, stored at its own time.</summary>
    private async Task<Guid> SeedPumpHistoryAsync(string status, string minute = "g")
    {
        var tenant = Guid.NewGuid();
        var at = $"'{Start:O}'::timestamptz + make_interval(mins => {minute})";
        await PlanTestSupport.SeedAsync(
            fx, tenant, "pump_snapshots",
            "(id, tenant_id, timestamp, device, pump_status, sys_created_at, sys_updated_at)",
            $"(left(@tid::text, 23) || '-' || lpad(to_hex(g), 12, '0'))::uuid, @tid, {at}, 'Trio', {status}, {at}, {at}",
            Rows);
        return tenant;
    }

    private async Task<NpgsqlConnection> PinnedAsync(Guid tenant)
    {
        var conn = await NpgsqlTestCommands.OpenAsync(fx.AppConnectionString);
        await conn.PinTenantAsync(tenant);
        return conn;
    }

    private static PumpSnapshotRepository Repository(NpgsqlConnection conn, Guid tenant, QueryPlans.LastReaderCapture? capture = null) =>
        new(new TestNocturneDbContextFactory(TestContexts.ContextOver(conn, tenant, capture is null ? [] : [capture])),
            new SystemAuditContext(), NullLogger<PumpSnapshotRepository>.Instance);

    /// <summary>The rows each statement read of <paramref name="table"/>.</summary>
    private static async Task<List<double>> RowsReadAsync(NpgsqlConnection conn, QueryPlans.LastReaderCapture capture, string table)
    {
        // At this size sorting the rest of the history can cost less than reading one page off the index.
        await conn.ExecuteAsync("SET enable_sort = off");
        var read = new List<double>();
        foreach (var command in capture.Commands)
            read.Add(ScannedRows(await QueryPlans.ExplainAnalyzeAsync(conn, command), table));
        return read;
    }

    /// <summary>The rows the scan of <paramref name="table"/> in <paramref name="plan"/> read, those its filter removed included.</summary>
    private static double ScannedRows(JsonElement plan, string table)
    {
        var scan = Nodes(plan[0].GetProperty("Plan")).Single(
            node => node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == table);
        return scan.GetProperty("Actual Rows").GetDouble()
            + (scan.TryGetProperty("Rows Removed by Filter", out var removed) ? removed.GetDouble() : 0);
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement node) =>
        node.TryGetProperty("Plans", out var children) ? [node, .. children.EnumerateArray().SelectMany(Nodes)] : [node];
}
