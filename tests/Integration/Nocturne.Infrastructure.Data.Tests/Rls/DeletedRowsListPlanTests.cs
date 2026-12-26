using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The lists of deleted rows read their page off an index that holds the tenant's rows alone, already in
/// order. Each tenant's user deletes are older than every row the system swept, so an index of all deleted
/// rows would pass the swept ones first, and another tenant's deletes are newer still.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class DeletedRowsListPlanTests(RlsCompletenessFixture fx)
{
    private const int LiveRows = 10_000;
    private const int SweptRows = 5_000;
    private const int UserDeletedRows = 100;

    [Theory]
    [InlineData(TreatmentRecordKind.Bolus, "boluses", "timestamp, insulin, automatic", "@at, 1.0, false")]
    [InlineData(TreatmentRecordKind.Carbs, "carb_intakes", "timestamp, carbs", "@at, 10")]
    [InlineData(TreatmentRecordKind.BgCheck, "bg_checks", "timestamp, glucose", "@at, 100")]
    [InlineData(TreatmentRecordKind.Note, "notes", "timestamp, text, is_announcement", "@at, 'n', false")]
    [InlineData(TreatmentRecordKind.DeviceEvent, "device_events", "timestamp, event_type", "@at, 'SiteChange'")]
    [InlineData(TreatmentRecordKind.BasalInjection, "basal_injections", "timestamp, units", "@at, 10")]
    [InlineData(TreatmentRecordKind.TempBasal, "temp_basals", "start_timestamp, origin", "@at, 'Algorithm'")]
    [InlineData(TreatmentRecordKind.Override, "state_spans", "start_timestamp, category, state, source, created_at, updated_at", "@at, 'Override', 'Custom', 'x', now(), now()")]
    [InlineData(TreatmentRecordKind.TemporaryTarget, "state_spans", "start_timestamp, category, state, source, created_at, updated_at", "@at, 'TemporaryTarget', 'Active', 'x', now(), now()")]
    public async Task The_users_deletes_are_read_off_the_index_of_user_deletes(
        TreatmentRecordKind kind, string table, string columns, string values)
    {
        var tenant = await SeedAsync(table, columns, values);
        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();

        var latest = await new DeletedTreatmentsReader(
                new SuppliedContextFactory(() => TestContexts.ContextOver(conn, tenant, capture)))
            .GetLatestAsync([kind], 50);

        latest.Should().HaveCount(50);
        await AssertPagedOffAsync(conn, capture.Commands[0], $"ix_{table}_tenant_user_deleted_at");
    }

    [Theory]
    [InlineData("boluses", "timestamp, insulin, automatic", "@at, 1.0, false")]
    [InlineData("sensor_glucose", "timestamp, mgdl", "@at, 100")]
    public async Task A_page_and_the_count_of_every_deleted_row_are_read_off_the_index_of_deleted_rows(
        string table, string columns, string values)
    {
        var tenant = await SeedAsync(table, columns, values);
        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var db = TestContexts.ContextOver(conn, tenant, capture);

        var (page, count) = table == "boluses"
            ? ((await db.GetDeletedAsync<BolusEntity>(100, 100)).Count, await db.CountDeletedAsync<BolusEntity>())
            : ((await db.GetDeletedAsync<SensorGlucoseEntity>(100, 100)).Count, await db.CountDeletedAsync<SensorGlucoseEntity>());

        page.Should().Be(100);
        count.Should().Be(SweptRows + UserDeletedRows);
        await AssertPagedOffAsync(conn, capture.Commands[0], $"ix_{table}_tenant_deleted_at");
        (await QueryPlans.ExplainAsync(conn, capture.Commands[1])).Descendants("Index Name")
            .Should().Equal($"ix_{table}_tenant_deleted_at");
    }

    private static async Task AssertPagedOffAsync(NpgsqlConnection conn, NpgsqlCommand read, string index)
    {
        JsonElement plan = await QueryPlans.ExplainAsync(conn, read);
        plan.Descendants("Index Name").Should().Contain(index, plan.ToString());
        plan.Descendants("Node Type").Should().NotContain(
            ["Seq Scan", "Sort", "Incremental Sort"], $"the index gives the order, so the read stops at its page; plan: {plan}");
    }

    private async Task<Guid> SeedAsync(string table, string columns, string values)
    {
        await using var conn = await fx.OpenMigratorConnectionAsync();
        var (tenant, other) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var (id, newerBy) in new[] { (tenant, 0), (other, 100) })
        {
            await conn.SeedTenantAsync(id, $"deleted-{id:N}", "deleted-list-plan-test");
            await conn.PinTenantAsync(id);
            foreach (var (rows, deletedAt, byUser) in new[]
                     {
                         (LiveRows, "NULL::timestamptz", false),
                         (SweptRows, $"now() - make_interval(mins => g) + make_interval(days => {newerBy})", false),
                         (UserDeletedRows, "now() - make_interval(days => 50, mins => g)", true),
                     })
            {
                await using var insert = conn.CreateCommand();
                insert.CommandText = $"""
                    INSERT INTO {table} (id, tenant_id, {columns}, deleted_at, deleted_by_user, sys_created_at, sys_updated_at)
                    SELECT gen_random_uuid(), @tid, {values.Replace("@at", "now() - make_interval(mins => g)")}, {deletedAt}, {byUser}, now(), now()
                    FROM generate_series(1, {rows}) g
                    """;
                insert.Parameters.AddWithValue("tid", id);
                await insert.ExecuteNonQueryAsync();
            }
        }

        await using var analyze = conn.CreateCommand();
        analyze.CommandText = $"ANALYZE {table}";
        await analyze.ExecuteNonQueryAsync();
        return tenant;
    }
}
