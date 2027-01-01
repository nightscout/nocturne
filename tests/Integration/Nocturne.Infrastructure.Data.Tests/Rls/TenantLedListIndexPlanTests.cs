using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The reads of a tenant's notifications, alert deliveries, tracker instances and compression lows, and the nightly purges of its archived
/// notifications and deleted devices and patient records, beside other tenants with as many rows and the same people. The
/// queries the repositories send are captured and explained as <c>nocturne_app</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TenantLedListIndexPlanTests(TenantLedListIndexPlanTests.Seeded db)
    : IClassFixture<TenantLedListIndexPlanTests.Seeded>
{
    private const string User = "user-1";
    private const string Source = "source-1";

    public sealed class Seeded() : MigratedDatabase("tenant_led_list_indexes")
    {
        public Guid Tenant { get; } = Guid.NewGuid();

        public Guid Definition { get; } = Guid.NewGuid();

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            await using var conn = await OpenMigratorConnectionAsync();
            foreach (var tenant in new[] { Tenant, Guid.NewGuid(), Guid.NewGuid() })
            {
                await conn.SeedTenantAsync(tenant, $"plan-{tenant:N}", "plan-test");
                await conn.PinTenantAsync(tenant);
                await using var insert = new NpgsqlCommand($"""
                    INSERT INTO in_app_notifications
                        (id, tenant_id, user_id, type, source, source_id, urgency, title, is_archived, archived_at, resolution_conditions_json)
                    SELECT gen_random_uuid(), @tid, 'user-' || g % 5, 'type-' || g % 7, 'source-' || g % 9, g::text, 'Info', 'T',
                           g % 20 <> 0, CASE WHEN g % 20 <> 0 THEN now() - make_interval(mins => g) END, CASE WHEN g % 3 = 0 THEN '[]'::jsonb END
                    FROM generate_series(1, 5000) g;
                    INSERT INTO tracker_definitions (id, tenant_id, created_by, name, category, icon, trigger_event_types, is_favorite, created_at)
                    VALUES (@definition, @tid, '{User}', 'Site', 0, 'i', '[]', false, now());
                    INSERT INTO tracker_instances (id, tenant_id, created_by, definition_id, started_at, completed_at)
                    SELECT gen_random_uuid(), @tid, '{User}', @definition, now() - make_interval(days => g),
                           CASE WHEN g > 3 THEN now() - make_interval(days => g - 1) END
                    FROM generate_series(1, 3000) g;
                    INSERT INTO compression_low_suggestions (id, tenant_id, start_mills, end_mills, confidence, status, night_of, created_at)
                    SELECT gen_random_uuid(), @tid, g, g + 1, 1, CASE WHEN g % 2 = 0 THEN 'Pending' ELSE 'Dismissed' END, current_date - g, 0
                    FROM generate_series(1, 3000) g;
                    WITH rule AS (
                        INSERT INTO alert_rules (id, tenant_id, name, condition_type, sort_order, severity)
                        VALUES (gen_random_uuid(), @tid, 'Low', 'threshold', 0, 'warning') RETURNING id),
                    excursion AS (
                        INSERT INTO alert_excursions (id, tenant_id, alert_rule_id, started_at)
                        SELECT gen_random_uuid(), @tid, id, now() FROM rule RETURNING id),
                    instance AS (
                        INSERT INTO alert_instances (id, tenant_id, alert_excursion_id, triggered_at)
                        SELECT gen_random_uuid(), @tid, id, now() FROM excursion RETURNING id)
                    INSERT INTO alert_deliveries (id, tenant_id, alert_instance_id, channel_type, destination, status, created_at)
                    SELECT gen_random_uuid(), @tid, id, 'webhook', 'd', CASE WHEN g % 500 = 0 THEN 'pending' ELSE 'delivered' END,
                           now() - make_interval(hours => g)
                    FROM instance, generate_series(1, 5000) g;
                    INSERT INTO devices (id, tenant_id, type, serial, deleted_at, deleted_by_user)
                    SELECT gen_random_uuid(), @tid, 't', g::text, CASE WHEN g % 100 = 0 THEN now() END, g % 100 = 0
                    FROM generate_series(1, 3000) g;
                    INSERT INTO patient_records (id, tenant_id, deleted_at, deleted_by_user)
                    SELECT gen_random_uuid(), @tid, CASE WHEN g > 1 THEN now() END, g > 1
                    FROM generate_series(1, 3000) g;
                    """, conn);
                insert.Parameters.AddWithValue("tid", tenant);
                insert.Parameters.AddWithValue("definition", tenant == Tenant ? Definition : Guid.NewGuid());
                await insert.ExecuteNonQueryAsync();
            }

            await using var analyze = new NpgsqlCommand("ANALYZE", conn);
            await analyze.ExecuteNonQueryAsync();
        }
    }

    private const string ByArchived = "ix_in_app_notifications_tenant_archived_user";
    private const string BySource = "ix_in_app_notifications_tenant_user_type_source";

    [Theory]
    [InlineData("the bell", ByArchived)]
    [InlineData("the ones that may resolve", ByArchived)]
    [InlineData("the unread of the bell", ByArchived)]
    [InlineData("everyone's of a source", ByArchived)]
    [InlineData("any of a source, archived or not", BySource)]
    [InlineData("the active one of a source", BySource)]
    public async Task Notifications_are_read_off_an_index_led_by_the_tenant(string read, string index)
    {
        var plan = await ReadPlanAsync("in_app_notifications", contexts =>
        {
            var notifications = new InAppNotificationRepository(contexts);
            return read switch
            {
                "the bell" => notifications.GetActiveAsync(User),
                "the ones that may resolve" => notifications.GetPendingResolutionAsync(),
                "the unread of the bell" => notifications.MarkAllAsReadAsync(User, []),
                "everyone's of a source" => notifications.GetEveryonesActiveBySourceAsync(Source),
                "any of a source, archived or not" => notifications.AnyBySourceAsync(User, "type-1", "36"),
                _ => notifications.FindBySourceAsync(User, "type-1", "36"),
            };
        });

        plan.Descendants("Index Name").Should().Equal([index], plan.ToString());
    }

    [Theory]
    [InlineData("the ones no one reported on")]
    [InlineData("the sends that owe a fallback")]
    [InlineData("the fallbacks not sent")]
    public async Task The_deliveries_an_alert_sweep_asks_for_are_read_off_the_index_of_their_status(string read)
    {
        var now = DateTime.UtcNow;
        var plan = await ReadPlanAsync("alert_deliveries", contexts =>
        {
            var alerts = new AlertRepository(contexts);
            return read switch
            {
                "the ones no one reported on" => alerts.GetUnreportedDeliveriesAsync([ChannelType.Webhook], now, default),
                "the sends that owe a fallback" => alerts.GetSendsOwingFallbackAsync([ChannelType.Webhook], now, now.AddHours(-1), default),
                _ => alerts.GetUnsentFallbacksAsync(now, now.AddHours(-1), default),
            };
        });

        var reads = ScansOf(plan, "alert_deliveries").ToList();
        reads.Should().NotBeEmpty().And.NotContain(scan => scan.GetProperty("Node Type").GetString() == "Seq Scan", plan.ToString());
        // The first alias is the sweep's own read; a second is the one that looks for a later fallback, by alert instance.
        reads.MinBy(scan => scan.GetProperty("Alias").GetString()!.Length)
            .Descendants("Index Name").Should().NotBeEmpty()
            .And.OnlyContain(name => name == "ix_alert_deliveries_tenant_status_created_at", plan.ToString());
    }

    [Theory]
    [InlineData("the running")]
    [InlineData("the history")]
    [InlineData("whether one ended since")]
    public async Task Tracker_instances_are_read_off_the_index_of_their_ends(string read)
    {
        var plan = await ReadPlanAsync("tracker_instances", contexts =>
        {
            var trackers = new TrackerRepository(contexts, TimeProvider.System);
            return read switch
            {
                "the running" => trackers.GetActiveInstancesAsync(),
                "the history" => trackers.GetCompletedInstancesAsync(100),
                _ => trackers.HasRunEndedAfterAsync(db.Definition, DateTime.UtcNow.AddDays(-5)),
            };
        });

        plan.Descendants("Index Name").Where(name => name.StartsWith("ix_tracker_instances_", StringComparison.Ordinal))
            .Should().Equal(["ix_tracker_instances_tenant_completed_at"], plan.ToString());
        if (read == "the history")
            plan.Descendants("Sort Key").Should().NotContain(key => key.Contains("completed_at"), plan.ToString());
    }

    [Theory]
    [InlineData("the pending of a night")]
    [InlineData("whether a night has any")]
    [InlineData("the list of a night")]
    public async Task Compression_lows_of_a_night_are_read_off_the_index_of_nights(string read)
    {
        var night = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10);
        var plan = await ReadPlanAsync("compression_low_suggestions", contexts =>
        {
            var lows = new CompressionLowRepository(contexts);
            return read switch
            {
                "the pending of a night" => lows.CountPendingForNightAsync(night),
                "whether a night has any" => lows.AnySuggestionExistsForNightAsync(night),
                _ => lows.GetSuggestionsAsync(nightOf: night),
            };
        });

        plan.Descendants("Index Name").Where(name => name.StartsWith("ix_compression_low_suggestions_", StringComparison.Ordinal))
            .Should().Equal(["ix_compression_low_suggestions_tenant_night_of"], plan.ToString());
    }

    [Fact]
    public async Task The_purge_of_archived_notifications_reads_the_archived_of_one_tenant()
    {
        var plan = await WritePlanAsync(contexts => new InAppNotificationRepository(contexts).DeleteArchivedBeforeAsync(DateTime.UtcNow.AddYears(-1)));

        plan.Descendants("Index Name").Should().Equal([ByArchived], plan.ToString());
    }

    [Theory]
    [InlineData(typeof(DeviceEntity), "devices")]
    [InlineData(typeof(PatientRecordEntity), "patient_records")]
    public async Task The_purge_of_deleted_rows_reads_the_deleted_of_one_tenant(Type entity, string table)
    {
        await using var model = TestContexts.Context(db.AppConnectionString);
        var plan = await WritePlanAsync(contexts => contexts.PurgeOlderThanAsync(
            db.Tenant, table, "deleted_at", TimeSpan.FromDays(30),
            userDeleteBlocksOf: model.Model.FindEntityType(entity), userDeletesOnly: PatientRecordRetention.Covers(entity)));

        plan.Descendants("Index Name").Should().Equal([$"ix_{table}_tenant_deleted_at"], plan.ToString());
    }

    private static IEnumerable<JsonElement> ScansOf(JsonElement node, string table) => node.ValueKind switch
    {
        JsonValueKind.Array => node.EnumerateArray().SelectMany(item => ScansOf(item, table)),
        JsonValueKind.Object when node.TryGetProperty("Relation Name", out var name) && name.GetString() == table => [node],
        JsonValueKind.Object => node.EnumerateObject().SelectMany(p => ScansOf(p.Value, table)),
        _ => [],
    };

    private async Task<JsonElement> ReadPlanAsync(string table, Func<INocturneDbContextFactory, Task> read)
    {
        var capture = new QueryPlans.LastReaderCapture();
        var plans = await PlansAsync(capture, () => capture.Commands, read);
        return plans.Should().ContainSingle(p => p.Descendants("Relation Name").Contains(table)).Subject;
    }

    private async Task<JsonElement> WritePlanAsync(Func<INocturneDbContextFactory, Task> write)
    {
        var capture = new QueryPlans.NonQueryCapture();
        return (await PlansAsync(capture, () => capture.Commands.Where(c => c.CommandText.Contains("DELETE", StringComparison.Ordinal)), write))
            .Should().ContainSingle().Subject;
    }

    private async Task<IReadOnlyList<JsonElement>> PlansAsync(
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor capture, Func<IEnumerable<NpgsqlCommand>> captured, Func<INocturneDbContextFactory, Task> send)
    {
        await using var conn = await db.OpenAppConnectionAsync();
        await conn.PinTenantAsync(db.Tenant);
        await using var ctx = TestContexts.ContextOver(conn, db.Tenant, capture);
        await send(new TestNocturneDbContextFactory(ctx));

        var plans = new List<JsonElement>();
        foreach (var command in captured().ToList())
            plans.Add(await QueryPlans.ExplainAsync(conn, command));
        return plans;
    }
}
