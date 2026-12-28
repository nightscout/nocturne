using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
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
    /// <summary>The row a page starts after, and the one at which an index without the row id shows that a time is over.</summary>
    private const int PastPage = 2;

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
            .Should().HaveCount(3).And.OnlyContain(rows => rows <= Page + PastPage);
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
        var plan = await QueryPlans.ExplainAnalyzeAsync(conn, capture.Commands[0]);
        plan.Descendants("Index Name").Should().Equal(["ix_pump_snapshots_tenant_history"], plan.ToString());
    }

    [Fact]
    public async Task A_page_of_temp_basals_that_take_no_rate_ends_after_the_rows_it_read()
    {
        var tenant = await SeedTempBasalsAsync(5);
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

    /// <summary>
    /// The one snapshot asked about says suspended. Behind a long silence the last report is searched back to the start of
    /// the history; right behind that report it only repeats it, and what is stored after it is searched to the end.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(Rows / 2 - 1, 0)]
    public async Task The_state_changes_of_the_pump_are_read_a_page_at_a_time(int lastReport, int changes)
    {
        var tenant = await SeedPumpHistoryAsync($"CASE WHEN g IN ({lastReport}, {Rows / 2}) THEN 'Pump suspended' END");
        await using var conn = await PinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();

        (await Repository(conn, tenant, capture).GetStateChangesAsync(
            DateTime.UnixEpoch, Start.AddMinutes(Rows / 2 - 1), Start.AddMinutes(Rows / 2), TimeSpan.FromDays(300)))
            .Should().HaveCount(changes);

        (await RowsReadAsync(conn, capture, "pump_snapshots")).Should().OnlyContain(rows => rows <= Page + PastPage);
    }

    [Fact]
    public async Task The_first_arrivals_are_kept_over_pages_and_those_of_one_instant_stay_together()
    {
        var tenant = await SeedPumpHistoryAsync("NULL");
        await using var conn = await PinnedAsync(tenant);
        await conn.ExecuteAsync($"UPDATE pump_snapshots SET sys_created_at = '{Start:O}' WHERE \"timestamp\" IN ('{Start.AddMinutes(1):O}', '{Start.AddMinutes(Page + 5):O}', '{Start.AddMinutes(Rows):O}')");
        var capture = new QueryPlans.LastReaderCapture();
        var repository = Repository(conn, tenant, capture);

        (await repository.GetArrivalsAsync(DateTime.UnixEpoch, null, 2)).Select(a => a.At)
            .Should().Equal(Start.AddMinutes(1), Start.AddMinutes(Page + 5), Start.AddMinutes(Rows));
        (await repository.GetArrivalsAsync(DateTime.UnixEpoch, Start, Page + 4)).Select(a => a.At)
            .Should().Equal(Enumerable.Range(2, Page + 5).Where(g => g != Page + 5).Select(g => Start.AddMinutes(g)));

        (await RowsReadAsync(conn, capture, "pump_snapshots")).Should().OnlyContain(rows => rows <= Page + PastPage);
    }

    [Fact]
    public async Task The_events_of_the_suspension_fold_are_read_a_page_at_a_time()
    {
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(
            fx, tenant, "device_events", "(id, tenant_id, timestamp, event_type, legacy_id, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, '{Start:O}'::timestamptz + make_interval(mins => g), 'SensorChange', g::text, '{Start:O}'::timestamptz + make_interval(mins => g), now()",
            Rows);
        await using var conn = await PinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        var repository = new DeviceEventRepository(
            new TestNocturneDbContextFactory(TestContexts.ContextOver(conn, tenant, capture)), Moq.Mock.Of<IDuplicateLinker>(),
            new SystemAuditContext(), NullLogger<DeviceEventRepository>.Instance);

        (await repository.GetKeyedArrivalsAsync(DateTime.UnixEpoch, null, [DeviceEventType.PumpSuspend], 1)).Should().BeEmpty();

        (await RowsReadAsync(conn, capture, "device_events")).Should().HaveCount(3).And.OnlyContain(rows => rows <= Page + PastPage);
    }

    /// <summary>A record stamped again while the arrivals are walked is met twice and counts once.</summary>
    [Fact]
    public async Task An_arrival_stamped_again_during_the_walk_does_not_make_the_page_short()
    {
        var tenant = await SeedPumpHistoryAsync("NULL");
        await using var conn = await PinnedAsync(tenant);
        await using var writer = await PinnedAsync(tenant);
        var restamp = new AfterFirstReader(() => writer.ExecuteAsync(
            $"UPDATE pump_snapshots SET sys_updated_at = now() + interval '1 day' WHERE \"timestamp\" = '{Start.AddMinutes(3):O}'"));
        var repository = new PumpSnapshotRepository(
            new TestNocturneDbContextFactory(TestContexts.ContextOver(conn, tenant, restamp)),
            new SystemAuditContext(), NullLogger<PumpSnapshotRepository>.Instance);

        var arrivals = await repository.GetArrivalsAsync(DateTime.UnixEpoch, Start.AddSeconds(1), 5);

        arrivals.Select(a => a.At).Should().Equal(Enumerable.Range(1, 5).Select(g => Start.AddMinutes(g)));
    }

    private sealed class AfterFirstReader(Func<Task> act) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private bool _acted;

        public override async ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!_acted)
            {
                _acted = true;
                await act();
            }

            return result;
        }
    }

    [Fact]
    public async Task The_clocks_of_a_source_are_searched_and_corrected_a_page_at_a_time()
    {
        var tenant = await SeedPumpHistoryAsync("NULL");
        await using var conn = await PinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        var repository = Repository(conn, tenant, capture);

        (await repository.FindFirstByClockAsync("none", (_, _) => true)).Should().BeNull();
        (await repository.FindFirstByClockAsync("source", (_, _) => true)).Should().BeNull("no snapshot has a clock");
        var (last, written) = await repository.CorrectClocksAsync("source", null, 2_000, snapshot => snapshot);

        (last!.Value.At, written).Should().Be((Start.AddMinutes(2_000), 0));
        (await RowsReadAsync(conn, capture, "pump_snapshots")).Should().OnlyContain(rows => rows <= Page + PastPage);
    }

    /// <summary>That of the relative ones is in the baseline only, not in the model, so nothing else names it.</summary>
    [Fact]
    public async Task The_schedule_derived_temp_basals_are_found_by_an_index_of_their_own()
    {
        var tenant = await SeedTempBasalsAsync(Rows);
        await using var conn = await PinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        var repository = new TempBasalRepository(
            new TestNocturneDbContextFactory(TestContexts.ContextOver(conn, tenant, capture)), Moq.Mock.Of<IDuplicateLinker>(),
            new SystemAuditContext(), NullLogger<TempBasalRepository>.Instance);

        (await repository.HasScheduleDerivedAsync()).Should().BeFalse();
        (await repository.GetScheduleDerivedAsync(null, null, null, 500)).Should().BeEmpty();

        var used = new List<string>();
        foreach (var command in capture.Commands)
            used.Add((await QueryPlans.ExplainGenericAsync(conn, command)).Descendants("Index Name").Should().ContainSingle().Subject);
        used.Should().Equal(
            "ix_temp_basals_relative", "ix_temp_basals_extended_bolus_correlation",
            "ix_temp_basals_relative", "ix_temp_basals_extended_bolus_correlation");
    }

    [Fact]
    public async Task The_treatments_marked_invalid_are_searched_a_page_at_a_time()
    {
        var tenant = await SeedTempBasalsAsync(Rows);
        await using var conn = await PinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();

        (await new DecomposedTreatmentKeys(TestContexts.ContextOver(conn, tenant, capture).AsFactory(), TimeProvider.System)
            .GetLiveInvalidLegacyIdsAsync()).Should().BeEmpty();

        var temps = new QueryPlans.LastReaderCapture();
        temps.Commands.AddRange(capture.Commands.Where(c => c.CommandText.Contains("temp_basals")));
        (await RowsReadAsync(conn, temps, "temp_basals")).Should().HaveCount(6).And.OnlyContain(rows => rows <= 5_000 + PastPage);
    }

    [Fact]
    public async Task The_repair_of_shared_correlation_ids_reads_rows_without_a_legacy_id_a_page_at_a_time()
    {
        var tenant = await SeedPumpHistoryAsync("NULL");
        await using var conn = await PinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();

        await new CorrelationIdRepair(TestContexts.ContextOver(conn, tenant, capture).AsFactory(), rowsPerRead: Page, rowsPerRepair: 5_000)
            .RepairAsync();

        var pump = new QueryPlans.LastReaderCapture();
        pump.Commands.AddRange(capture.Commands.Where(c => c.CommandText.Contains("pump_snapshots")));
        (await RowsReadAsync(conn, pump, "pump_snapshots")).Should().HaveCount(3).And.OnlyContain(rows => rows <= Page + PastPage);
    }

    private async Task<Guid> SeedTempBasalsAsync(int rows)
    {
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(
            fx, tenant, "temp_basals", "(id, tenant_id, start_timestamp, end_timestamp, rate, origin, app, device)",
            $"gen_random_uuid(), @tid, '{Start:O}'::timestamptz + make_interval(mins => g), '{Start:O}'::timestamptz + make_interval(mins => g + 5), 1, 'Algorithm', 'Trio', 'Trio'",
            rows);
        return tenant;
    }

    /// <summary>One snapshot a minute, or at the minute <paramref name="minute"/> gives, stored at its own time.</summary>
    private async Task<Guid> SeedPumpHistoryAsync(string status, string minute = "g")
    {
        var tenant = Guid.NewGuid();
        var at = $"'{Start:O}'::timestamptz + make_interval(mins => {minute})";
        await PlanTestSupport.SeedAsync(
            fx, tenant, "pump_snapshots",
            "(id, tenant_id, timestamp, device, data_source, pump_status, sys_created_at, sys_updated_at)",
            $"(left(@tid::text, 23) || '-' || lpad(to_hex(g), 12, '0'))::uuid, @tid, {at}, 'Trio', 'source', {status}, {at}, {at}",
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

    /// <summary>The rows the scans of <paramref name="table"/> in <paramref name="plan"/> read, those its filter removed included.</summary>
    private static double ScannedRows(JsonElement plan, string table)
    {
        return Nodes(plan[0].GetProperty("Plan"))
            .Where(node => node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == table)
            .Sum(scan => scan.GetProperty("Actual Rows").GetDouble()
                + (scan.TryGetProperty("Rows Removed by Filter", out var removed) ? removed.GetDouble() : 0));
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement node) =>
        node.TryGetProperty("Plans", out var children) ? [node, .. children.EnumerateArray().SelectMany(Nodes)] : [node];
}
