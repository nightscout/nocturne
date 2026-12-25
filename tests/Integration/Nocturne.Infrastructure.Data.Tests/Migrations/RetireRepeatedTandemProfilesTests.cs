using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>RetireRepeatedTandemProfiles</c> on a real PostgreSQL as the migrator. Each case is a tenant of its own whose
/// profile documents, an hour apart, are named in order by one letter for their content; then it runs again.
/// </summary>
public class RetireRepeatedTandemProfilesFixture : IAsyncLifetime
{
    internal const string Previous = "20261224212031_EndOpenUploadedExercises";
    internal const int Many = 10_000;
    private const string Both = "both stores";

    internal static readonly string[] Tables =
        ["therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules"];

    private static readonly DateTime Start = new(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Written = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>One document. <c>Marked</c> and <c>Default</c> name its store that holds the default mark, and the one it recorded.</summary>
    internal sealed record Doc(
        char Content, string? Marked = null, string? Default = "Weekday", string Device = "tconnectsync-connector",
        string? Source = null, string? Without = null, bool DeletedByAPerson = false, bool SplitTimes = false, double AtHour = -1);

    internal sealed record Case(string Name, Doc[] Docs, string Kept, double? LoneBasalAtHour = null)
    {
        /// <summary>The migration takes tenants in id order, and <see cref="Many"/> first, so its plan is made for it.</summary>
        public Guid Tenant { get; } = Name == nameof(Many) ? new Guid("00000000-0000-7000-8000-000000000001") : Guid.NewGuid();
    }

    internal static readonly Case[] Cases =
    [
        new("ABA", [new('A'), new('A'), new('A'), new('B'), new('B'), new('A'), new('A', "Weekday")], "0,3,5"),
        new("AnotherUploadBetween", [new('A'), new('A', Device: "AAPS"), new('A'), new('A', "Weekday")], "0,1,2"),
        new("LoneScheduleBetween", [new('A'), new('A'), new('A', "Weekday")], "0,1", LoneBasalAtHour: 0.5),
        new("LoneScheduleAtTheTimeOfARepeat", [new('A'), new('A'), new('A', "Weekday")], "0,1,2", LoneBasalAtHour: 1),
        new("AStoreWithoutItsSchedule", [new('A'), new('A', Without: "basal_schedules"), new('A', "Weekday")], "0,1,2"),
        new("AnotherActiveProfile", [new('A'), new('A', Default: "Sport"), new('A', "Weekday")], "0,1,2"),
        new("AChosenDefaultOnTheNewest", [new('A'), new('A'), new('A', "Sport")], "0,2"),
        new("AChosenDefaultInThePast", [new('A'), new('A', "Sport"), new('A'), new('A')], "0,1,2,3"),
        new("NoRecordedDefault", [new('A', Default: null), new('A', Default: null), new('A', "Weekday", Default: null)], "0"),
        new("MarkedDifferently", [new('A', "Sport", null), new('A', "Weekday", null), new('A', null, null)], "0,1"),
        new("TwoMarksInOneDocument", [new('A', Default: null), new('A', Both, null)], "0,1"),
        new("SourceNamed", [new('A', Source: "tconnectsync-connector"), new('A', "Weekday", Source: "tconnectsync-connector")], "0"),
        new("CopiedFromNightscout", [new('A', Source: "nightscout-connector"), new('A', "Weekday", Source: "nightscout-connector")], "0,1"),
        new("NotTandem", [new('A', Device: "Loop"), new('A', "Weekday", Device: "Loop")], "0,1"),
        new("DeletedByAPersonBetween", [new('A'), new('B', DeletedByAPerson: true), new('A', "Weekday")], "0"),
        new("OneStoreMoved", [new('A'), new('A', SplitTimes: true), new('A', "Weekday")], "0,1,2"),
        new("AtOneTime", [new('A', AtHour: 0), new('A', "Weekday", AtHour: 0)], "0"),
        new("TwoContentsAtOneTime", [new('B', AtHour: 0), new('A', AtHour: 0), new('A', AtHour: 1), new('A', "Weekday", AtHour: 2)], "0,1,2"),
        new("ARepeatAtTheTimeOfAChange", [new('A'), new('A', AtHour: 1), new('B', "Weekday", AtHour: 1)], "0,1,2"),
        new("Many", [.. Enumerable.Range(0, Many).Select(i => new Doc('A', i == Many - 1 ? "Weekday" : null))], "0"),
    ];

    internal string Migrator { get; private set; } = string.Empty;
    internal string App { get; private set; } = string.Empty;
    internal TimeSpan Took { get; private set; }
    internal Dictionary<string, List<Row>> Before { get; private set; } = [];
    internal Dictionary<string, List<Row>> AfterUp { get; private set; } = [];
    internal Dictionary<string, List<Row>> AfterSecondUp { get; private set; } = [];
    internal Dictionary<string, List<Audit>> AuditAfterUp { get; private set; } = [];
    internal Dictionary<string, List<Audit>> AuditAfterSecondUp { get; private set; } = [];

    internal sealed record Row(
        string Table, int Document, string Store, bool Live, bool DeletedByUser, bool Marked, DateTime SysUpdatedAt, DateTime Timestamp);

    internal sealed record Audit(string EntityType, string Action, string Changes, string? AuthType, string? Endpoint);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "retire_repeated_tandem_profiles");
        (Migrator, App) = (database.MigratorConnectionString, database.AppConnectionString);
        await using (var conn = await NpgsqlTestCommands.OpenAsync(Migrator))
        {
            foreach (var table in Tables)
                await conn.ExecuteAsync($"ALTER TABLE {table} SET (autovacuum_enabled = false)");
            foreach (var @case in Cases.Where(c => c.Name != nameof(Many)))
                await SeedAsync(conn, @case);
            // The planner then expects the long tenant to hold as little as the others.
            foreach (var table in Tables)
                await conn.ExecuteAsync($"ANALYZE {table}");
            await SeedAsync(conn, Cases.Single(c => c.Name == nameof(Many)));
        }

        Before = await RowsAsync();
        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(Migrator)))
        {
            var clock = Stopwatch.StartNew();
            await context.GetService<IMigrator>().MigrateAsync("20261225034243_RetireRepeatedTandemProfiles");
            Took = clock.Elapsed;
            await context.GetService<IMigrator>().MigrateAsync();
        }

        AfterUp = await RowsAsync();
        AuditAfterUp = await AuditsAsync();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, RetireRepeatedTandemProfiles.CleanupSql);
        AfterSecondUp = await RowsAsync();
        AuditAfterSecondUp = await AuditsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task SeedAsync(NpgsqlConnection conn, Case @case)
    {
        await conn.SeedTenantAsync(@case.Tenant, $"tandem-{@case.Tenant:N}", @case.Name);
        await conn.PinTenantAsync(@case.Tenant);
        var longTenant = @case.Name == nameof(Many);
        foreach (var i in longTenant ? [0, Many - 1] : Enumerable.Range(0, @case.Docs.Length))
        {
            var doc = @case.Docs[i];
            foreach (var store in new[] { "Weekday", "Sport" })
            {
                var at = Start.AddHours(doc.AtHour >= 0 ? doc.AtHour : i);
                if (doc.SplitTimes && store == "Sport")
                    at = at.AddMinutes(1);
                foreach (var table in Tables.Where(table => table != doc.Without))
                {
                    await using var cmd = conn.CreateCommand();
                    var settings = table == "therapy_settings";
                    cmd.CommandText = $"""
                        INSERT INTO {table} (id, tenant_id, timestamp, profile_name, legacy_id, correlation_id, device, data_source,
                            deleted_at, deleted_by_user, sys_created_at, sys_updated_at,
                            {(settings ? "units, dia, delay, is_default, is_externally_managed, entered_by, start_date, document_default_profile" : "entries_json")})
                        VALUES (gen_random_uuid(), @tenant, @at, @store, @legacy, gen_random_uuid(), @device, @source,
                            @deleted, @deleted IS NOT NULL, @written, @written,
                            {(settings ? "'mg/dl', @value, 0, @marked, false, @device, @start, @default" : "jsonb_build_array(jsonb_build_object('time', '00:00', 'value', @value))")})
                        """;
                    cmd.Parameters.AddWithValue("tenant", @case.Tenant);
                    cmd.Parameters.AddWithValue("at", at);
                    cmd.Parameters.AddWithValue("store", store);
                    cmd.Parameters.AddWithValue("legacy", $"{DocumentId(i)}:{store}");
                    cmd.Parameters.AddWithValue("device", doc.Device);
                    cmd.Parameters.AddWithValue("source", (object?)doc.Source ?? DBNull.Value);
                    cmd.Parameters.Add(new NpgsqlParameter("deleted", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = doc.DeletedByAPerson ? Written : DBNull.Value });
                    cmd.Parameters.AddWithValue("written", Written.AddSeconds(i));
                    cmd.Parameters.AddWithValue("value", (double)(doc.Content - 'A' + 4));
                    if (settings)
                    {
                        cmd.Parameters.AddWithValue("marked", doc.Marked == store || doc.Marked == Both);
                        cmd.Parameters.AddWithValue("start", at.ToString("O"));
                        cmd.Parameters.AddWithValue("default", (object?)doc.Default ?? DBNull.Value);
                    }

                    await cmd.ExecuteNonQueryAsync();
                }
            }
        }

        foreach (var table in Tables.Where(_ => longTenant))
            await conn.ExecuteAsync($"""
                INSERT INTO {table}
                SELECT copy.*
                FROM {table} r
                CROSS JOIN generate_series(1, {Many - 2}) i
                CROSS JOIN LATERAL jsonb_populate_record(r, jsonb_build_object(
                    'id', gen_random_uuid(), 'correlation_id', gen_random_uuid(), 'timestamp', r.timestamp + make_interval(hours => i),
                    'legacy_id', '00000000-0000-7000-8000-' || lpad(to_hex(i), 12, '0') || ':' || r.profile_name)) copy
                WHERE r.tenant_id = '{@case.Tenant}' AND r.legacy_id LIKE '{DocumentId(0)}:%'
                """);

        if (@case.LoneBasalAtHour is { } hour)
            await conn.ExecuteAsync($"""
                INSERT INTO basal_schedules (id, tenant_id, timestamp, profile_name, entries_json, deleted_by_user, sys_created_at, sys_updated_at)
                VALUES (gen_random_uuid(), '{@case.Tenant}', '{Start.AddHours(hour):O}', 'Weekday', '[]', false, now(), now())
                """);
    }

    private static string DocumentId(int i) => $"00000000-0000-7000-8000-{i:x12}";

    private async Task<Dictionary<string, List<Row>>> RowsAsync()
    {
        var rows = new Dictionary<string, List<Row>>();
        foreach (var @case in Cases)
        {
            rows[@case.Name] = [];
            foreach (var table in Tables)
                rows[@case.Name].AddRange(await NpgsqlTestCommands.QueryAsTenantAsync(Migrator, @case.Tenant,
                    $"""
                    SELECT legacy_id, profile_name, deleted_at IS NULL, deleted_by_user,
                           {(table == "therapy_settings" ? "is_default" : "false")}, sys_updated_at, timestamp
                    FROM {table} WHERE tenant_id = '{@case.Tenant}' AND legacy_id IS NOT NULL ORDER BY legacy_id
                    """,
                    r => new Row(
                        table, Convert.ToInt32(r.GetString(0)[24..36], 16), r.GetString(1), r.GetBoolean(2), r.GetBoolean(3),
                        r.GetBoolean(4), r.GetFieldValue<DateTime>(5), r.GetFieldValue<DateTime>(6))));
        }

        return rows;
    }

    private async Task<Dictionary<string, List<Audit>>> AuditsAsync()
    {
        var audits = new Dictionary<string, List<Audit>>();
        foreach (var @case in Cases)
            audits[@case.Name] = await NpgsqlTestCommands.QueryAsTenantAsync(Migrator, @case.Tenant,
                $"SELECT entity_type, action, changes::text, auth_type, endpoint FROM mutation_audit_log WHERE tenant_id = '{@case.Tenant}' ORDER BY entity_type",
                r => new Audit(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        return audits;
    }
}

[Trait("Category", "Integration")]
public class RetireRepeatedTandemProfilesTests(RetireRepeatedTandemProfilesFixture fixture)
    : IClassFixture<RetireRepeatedTandemProfilesFixture>
{
    public static TheoryData<string> Names => [.. RetireRepeatedTandemProfilesFixture.Cases.Select(c => c.Name)];

    private static RetireRepeatedTandemProfilesFixture.Case Of(string name) =>
        RetireRepeatedTandemProfilesFixture.Cases.Single(c => c.Name == name);

    [Theory]
    [MemberData(nameof(Names))]
    public void Up_keeps_the_first_document_of_each_run_whole_and_removes_the_rest_from_every_table(string name)
    {
        var kept = Of(name).Kept.Split(',').Select(int.Parse).ToHashSet();

        foreach (var row in fixture.AfterUp[name].Where(r => !Of(name).Docs[r.Document].DeletedByAPerson))
            row.Live.Should().Be(kept.Contains(row.Document), $"{row.Table} {row.Document} {row.Store}");
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Up_changes_nothing_but_the_delete_and_the_mark(string name)
    {
        fixture.AfterUp[name].Select(r => r with { Live = true, Marked = false }).Should().Equal(
            fixture.Before[name].Select(r => r with { Live = true, Marked = false }),
            "the change stamp stays, and the system's delete is not the person's");
    }

    [Theory]
    [InlineData("ABA", 5, "Weekday")]
    [InlineData("AChosenDefaultOnTheNewest", 2, "Sport")]
    [InlineData("AChosenDefaultInThePast", 1, "Sport")]
    [InlineData("NoRecordedDefault", 0, "Weekday")]
    [InlineData("AtOneTime", 0, "Weekday")]
    [InlineData("Many", 0, "Weekday")]
    public void Up_leaves_the_default_mark_on_one_live_row(string name, int document, string store)
    {
        fixture.AfterUp[name].Where(r => r is { Live: true, Marked: true }).Select(r => (r.Document, r.Store))
            .Should().Equal((document, store));
    }

    [Fact]
    public void Up_leaves_the_mark_on_the_removed_row_so_the_delete_can_be_undone()
    {
        fixture.AfterUp["ABA"].Where(r => r is { Live: false, Marked: true }).Select(r => (r.Document, r.Store)).Should().Equal((6, "Weekday"));
    }

    [Fact]
    public void Up_writes_one_system_summary_row_a_table()
    {
        var audits = fixture.AuditAfterUp["ABA"];

        audits.Select(a => a.EntityType).Should().Equal(
            "BasalSchedule", "CarbRatioSchedule", "SensitivitySchedule", "TargetRangeSchedule", "TherapySettings");
        audits.Should().OnlyContain(a => a.Action == "bulk_delete" && a.AuthType == SystemAuditContext.SystemAuthType
            && a.Endpoint == RetireRepeatedTandemProfiles.Endpoint);
        foreach (var audit in audits)
        {
            using var changes = JsonDocument.Parse(audit.Changes);
            changes.RootElement.GetProperty("count").GetInt32().Should().Be(8, "four documents of two stores went");
            changes.RootElement.GetProperty("scope").GetString().Should().Be(RetireRepeatedTandemProfiles.Scope);
        }

        fixture.AuditAfterUp["NotTandem"].Should().BeEmpty();
    }

    [Fact]
    public void Up_does_not_compare_every_document_of_a_long_tenant_with_every_other()
    {
        fixture.Took.Should().BeLessThan(TimeSpan.FromSeconds(15), "a plan that reads each row once takes about three seconds");
    }

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
        fixture.AuditAfterSecondUp.Should().BeEquivalentTo(fixture.AuditAfterUp);
    }

    /// <summary>
    /// The removed rows stay in the table, so a read is bounded only if it reads the live ones through an index that
    /// leaves the deleted out.
    /// </summary>
    [Fact]
    public async Task Ranking_the_documents_reads_only_the_live_rows()
    {
        var tenant = Of("Many").Tenant;
        await NpgsqlTestCommands.ExecuteAsync(fixture.Migrator, "ANALYZE therapy_settings");
        await using var source = NpgsqlDataSource.Create(fixture.App);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var repository = new TherapySettingsRepository(
            ctx.AsFactory(), SystemAuditContext.ForService("test"), NullLogger<TherapySettingsRepository>.Instance);

        (await repository.GetDocumentsAsync(1, 0, descending: true)).Should().ContainSingle().Which.Should().HaveCount(2);

        capture.Commands.Should().HaveCount(2, "the newest id, then its rows");
        foreach (var command in capture.Commands)
        {
            var plan = await QueryPlans.ExplainAsync(conn, command);
            plan.Descendants("Index Name").Should().OnlyContain(
                index => index == "ix_therapy_settings_tenant_source_timestamp" || index == "ix_therapy_settings_tenant_device_source", plan.ToString());
            plan.Descendants("Node Type").Should().NotContain("Seq Scan", plan.ToString());
        }
    }
}
