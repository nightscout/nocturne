using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The reads of a tenant's food catalog, food log, and deleted device statuses and profiles, beside another tenant with
/// as many rows. The queries the repositories send are captured and explained as <c>nocturne_app</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TenantLedCatalogIndexPlanTests(TenantLedCatalogIndexPlanTests.Seeded db)
    : IClassFixture<TenantLedCatalogIndexPlanTests.Seeded>
{
    private const string Source = "loop";

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public sealed class Seeded() : MigratedDatabase("tenant_led_catalog_indexes")
    {
        private const int Rows = 5_000;

        public Guid Tenant { get; } = Guid.NewGuid();

        public static readonly IReadOnlyDictionary<string, (string Columns, string Values)> KeptDeletedTables =
            new Dictionary<string, (string, string)>
            {
                ["aps_snapshots"] = ("aps_system, enacted", "'OpenAps', false"),
                ["pump_snapshots"] = ("reservoir", "100"),
                ["uploader_snapshots"] = ("battery", "50"),
                ["device_status_extras"] = ("correlation_id", "gen_random_uuid()"),
                ["therapy_settings"] = ("profile_name, dia, carbs_hr, delay, is_default, is_externally_managed", "'P', 5, 20, 20, true, false"),
                ["basal_schedules"] = ("profile_name, entries_json", "'P', '[]'"),
                ["carb_ratio_schedules"] = ("profile_name, entries_json", "'P', '[]'"),
                ["sensitivity_schedules"] = ("profile_name, entries_json", "'P', '[]'"),
                ["target_range_schedules"] = ("profile_name, entries_json", "'P', '[]'"),
            };

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            await using var conn = await OpenMigratorConnectionAsync();
            foreach (var tenant in new[] { Tenant, Guid.NewGuid() })
            {
                await conn.SeedTenantAsync(tenant, $"plan-{tenant:N}", "plan-test");
                await conn.PinTenantAsync(tenant);
                var kept = string.Join("\n", KeptDeletedTables.Select(table => $"""
                    INSERT INTO {table.Key} (id, tenant_id, timestamp, data_source, deleted_at, deleted_by_user, sys_created_at, sys_updated_at, {table.Value.Columns})
                    SELECT gen_random_uuid(), @tid, now() - make_interval(mins => g), '{Source}',
                           CASE WHEN g % 50 = 0 THEN now() END, g % 100 = 0, now(), now(), {table.Value.Values}
                    FROM generate_series(1, {Rows}) g;
                    """));
                await using var insert = new NpgsqlCommand($"""
                    INSERT INTO foods (id, tenant_id, type, category, subcategory, name, portion, carbs, fat, protein, energy, hide_after_use, hidden, deleted_at)
                    SELECT gen_random_uuid(), @tid, CASE WHEN g % 50 = 0 THEN 'quickpick' ELSE 'food' END, 'c' || g % 20, 's', md5(g::text),
                           100, 10, 1, 1, 1, false, false, CASE WHEN g % 25 = 0 THEN now() END
                    FROM generate_series(1, {Rows}) g;
                    INSERT INTO connector_food_entries
                        (id, tenant_id, connector_source, external_entry_id, external_food_id, consumed_at, meal_name, carbs, protein, fat, energy, servings, status)
                    SELECT gen_random_uuid(), @tid, CASE WHEN g % 2 = 0 THEN '{Source}' ELSE 'other' END, g::text, g::text,
                           now() - make_interval(hours => g), 'Lunch', 10, 1, 1, 100, 1, CASE WHEN g % 3 = 0 THEN 'Pending' ELSE 'Matched' END
                    FROM generate_series(1, {Rows}) g;
                    {kept}
                    """, conn);
                insert.Parameters.AddWithValue("tid", tenant);
                await insert.ExecuteNonQueryAsync();
            }

            await using var analyze = new NpgsqlCommand("ANALYZE", conn);
            await analyze.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("a")]
    public async Task A_page_of_the_food_list_stops_on_the_index_of_names(string? text)
    {
        var plans = await ReadPlansAsync(async contexts =>
            (await new FoodRepository(contexts, NullLogger<FoodRepository>.Instance).SearchFoodAsync(text, 50, 0)).Should().HaveCount(50));

        var plan = plans.Should().ContainSingle().Subject;
        plan.Descendants("Index Name").Should().Equal(["ix_foods_tenant_name"], plan.ToString());
        plan.Descendants("Node Type").Should().NotContain(["Sort", "Incremental Sort"], plan.ToString());
    }

    public static TheoryData<string> FoodLogReads => ["the entries that wait", "the entries without carbs", "the entries of a source", "the entries a source no longer holds", "the sources since"];

    [Theory]
    [MemberData(nameof(FoodLogReads))]
    public async Task A_window_of_the_food_log_is_read_off_the_index_of_its_times(string read)
    {
        var from = Now.AddDays(-2);
        var plans = await ReadPlansAsync(async contexts =>
        {
            var entries = new ConnectorFoodEntryRepository(contexts, NullLogger<ConnectorFoodEntryRepository>.Instance, TimeProvider.System);
            await (read switch
            {
                "the entries that wait" => entries.GetPendingInTimeRangeAsync(from, Now),
                "the entries without carbs" => entries.GetUnlinkedWithoutCarbsAsync(from, Now),
                "the entries of a source" => entries.GetBySourceConsumedInAsync(Source, from, Now),
                "the entries a source no longer holds" => entries.FindMissingAsync(Source, from, Now, new HashSet<string>()),
                _ => (Task)Sources(contexts).SourcesSinceAsync(from.UtcDateTime, default),
            });
        });

        var plan = plans.Should().ContainSingle(p => p.Descendants("Relation Name").Contains("connector_food_entries")).Subject;
        plan.Descendants("Index Name").Where(name => name.StartsWith("ix_connector_food_entries_", StringComparison.Ordinal))
            .Should().Equal(["ix_connector_food_entries_tenant_consumed_at"], plan.ToString());
    }

    [Fact]
    public async Task A_release_of_a_source_reads_its_deletes_off_the_index_of_deleted_rows()
    {
        await using var conn = await OpenAppAsync();
        var capture = new QueryPlans.NonQueryCapture();
        await using var ctx = TestContexts.ContextOver(conn, db.Tenant, capture);

        await Sources(new TestNocturneDbContextFactory(ctx)).AllowReimportAsync(RecordSelector.ForSource(Source), default);

        foreach (var table in Seeded.KeptDeletedTables.Keys)
        {
            var releases = capture.Commands.Where(c => c.CommandText.TrimStart().StartsWith($"UPDATE {table} ", StringComparison.Ordinal)).ToList();
            releases.Should().NotBeEmpty(table);
            foreach (var release in releases)
            {
                var plan = await QueryPlans.ExplainAsync(conn, release);
                plan.Descendants("Index Name").Should().Contain($"ix_{table}_tenant_deleted_at", plan.ToString());
            }
        }
    }

    [Fact]
    public async Task The_deleted_profile_documents_are_read_off_the_index_of_deleted_rows()
    {
        var plans = await ReadPlansAsync(async contexts =>
            await new TherapySettingsRepository(contexts, new TestAuditActor(), NullLogger<TherapySettingsRepository>.Instance)
                .GetServedDeletedDocumentIdsAsync(["0123456789abcdef01234567"]));

        var plan = plans.Should().ContainSingle(p => p.Descendants("Relation Name").Contains("therapy_settings")).Subject;
        plan.Descendants("Index Name").Should().Equal(["ix_therapy_settings_tenant_deleted_at"], plan.ToString());
    }

    /// <summary>
    /// The rule on the model (<c>ModelConventionTests.NoIndexOfARecordTable_LeavesOutTheTenant</c>) sees no index that
    /// only a migration knows of.
    /// </summary>
    [Fact]
    public async Task No_index_of_these_tables_leaves_out_the_tenant_unknown_to_the_model()
    {
        await using var conn = await db.OpenMigratorConnectionAsync();
        await using var ctx = TestContexts.ContextOver(conn, db.Tenant);
        var tables = V3CollectionTables.TableNames(ctx.Model).Append("connector_food_entries").ToArray();
        var modelled = ctx.Model.GetEntityTypes().Where(e => tables.Contains(e.GetTableName()))
            .SelectMany(e => e.GetIndexes().Select(i => i.GetDatabaseName()).Concat(e.GetKeys().Select(k => k.GetName())))
            .ToHashSet();

        await using var read = new NpgsqlCommand("""
            SELECT indexname FROM pg_indexes
            WHERE schemaname = 'public' AND tablename = ANY(@tables) AND indexdef NOT LIKE '% USING btree (tenant_id%'
            """, conn);
        read.Parameters.AddWithValue("tables", tables);
        var stored = new List<string>();
        await using (var reader = await read.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                stored.Add(reader.GetString(0));
        }

        stored.Should().Contain("ix_aps_snapshots_correlation_id").And.OnlyContain(name => modelled.Contains(name));
    }

    private static SourceOwnedDataRepository Sources(INocturneDbContextFactory contexts) =>
        new(contexts, new TestAuditActor(), Mock.Of<IStatusOverrideKeeper>());

    private async Task<NpgsqlConnection> OpenAppAsync()
    {
        var conn = await db.OpenAppConnectionAsync();
        await conn.PinTenantAsync(db.Tenant);
        return conn;
    }

    /// <summary>The plans of the queries <paramref name="read"/> sends, for the values it sends.</summary>
    private async Task<IReadOnlyList<JsonElement>> ReadPlansAsync(Func<INocturneDbContextFactory, Task> read)
    {
        await using var conn = await OpenAppAsync();
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, db.Tenant, capture);
        await read(new TestNocturneDbContextFactory(ctx));

        var plans = new List<JsonElement>();
        foreach (var command in capture.Commands)
            plans.Add(await QueryPlans.ExplainAsync(conn, command));
        return plans;
    }
}
