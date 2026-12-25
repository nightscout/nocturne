using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Migration;

/// <summary>
/// Runs the SQL of <see cref="JoinSplitStatusesAndMeals"/> as the migrator, which row level security binds, over
/// records split as a writer limited to 24 hours left them: each is uploaded whole, then a part of it is given a
/// correlation id of its own. Then reads and deletes them over the API. The rules on which rows are joined are
/// tested on seeded rows.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public partial class JoinSplitStatusesAndMealsTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly string[] Tables =
    [
        "aps_snapshots", "pump_snapshots", "uploader_snapshots", "device_status_extras", "sensor_state_reports",
        "boluses", "carb_intakes", "bolus_calculations", "bg_checks", "notes", "device_events", "temp_basals",
    ];

    private static readonly string[] Companions = ["bolus_calculations", "bg_checks", "notes", "device_events", "temp_basals"];

    /// <summary>The split groups of the tenant, as #5232 counts them: legacy ids whose snapshots, or whose bolus and carbs, differ.</summary>
    private const string CountSql = """
        SELECT
            (SELECT count(*) FROM (
                SELECT legacy_id FROM (
                    SELECT legacy_id, correlation_id FROM aps_snapshots WHERE deleted_at IS NULL AND legacy_id <> ''
                    UNION ALL SELECT legacy_id, correlation_id FROM pump_snapshots WHERE deleted_at IS NULL AND legacy_id <> ''
                    UNION ALL SELECT legacy_id, correlation_id FROM uploader_snapshots WHERE deleted_at IS NULL AND legacy_id <> '') s
                GROUP BY legacy_id HAVING count(DISTINCT correlation_id) > 1) g)
            + (SELECT count(*) FROM boluses b JOIN carb_intakes c ON c.tenant_id = b.tenant_id AND c.legacy_id = b.legacy_id
               WHERE b.deleted_at IS NULL AND c.deleted_at IS NULL AND b.legacy_id <> '' AND b.correlation_id <> c.correlation_id)
        """;

    private readonly DateTime _at = ThreeDaysAgo();

    [Fact]
    public async Task A_split_status_with_extras_and_a_sensor_state_reads_as_one_and_a_delete_takes_every_row()
    {
        var id = NewId();
        await PostStatusAsync(id);
        await SplitAsync("aps_snapshots", id);
        // The extras and the report went with the part the limited writer added.
        var added = await CorrelationAsync("aps_snapshots", id);
        await ExecuteAsync("UPDATE device_status_extras SET correlation_id = @to", ("to", added));
        await ExecuteAsync("UPDATE sensor_state_reports SET correlation_id = @to", ("to", added));
        var kept = await CorrelationAsync("pump_snapshots", id);
        await StoredFirstAsync("pump_snapshots", id);
        (await V1StatusesAsync()).Should().HaveCount(2, "the parts read as two statuses");
        var (_, cursor) = await HistoryAsync("devicestatus", 0);

        var notices = await RunAsync();

        (await RowsAsync()).Values.Select(r => r.Correlation).Distinct().Should().Equal(kept);
        notices.Should().ContainSingle().Which.Should().Contain("joined 1 device statuses (1 snapshots, 2 extras rows");
        var status = (await V1StatusesAsync()).Should().ContainSingle().Subject;
        status.GetProperty("_id").GetString().Should().Be(id);
        foreach (var part in new[] { "openaps", "pump", "uploader", "xdripjs" })
            status.TryGetProperty(part, out _).Should().BeTrue($"the status has its {part} part");
        var (documents, _) = await HistoryAsync("devicestatus", cursor);
        documents.Should().ContainSingle().Which.GetProperty("identifier").GetString().Should().Be(id);
        IsDeletion(documents[0]).Should().BeFalse();

        (await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/{id}")).EnsureSuccessStatusCode();

        (await RowsAsync()).Values.Should().OnlyContain(r => r.Deleted).And.HaveCount(5);
    }

    [Fact]
    public async Task A_split_meal_with_a_calculation_reads_as_one_treatment_and_a_delete_takes_every_row()
    {
        var id = NewId();
        await PostAsync("/api/v1/treatments", Meal(id, 2, 30));
        var kept = await CorrelationAsync("boluses", id);
        await SplitAsync("carb_intakes", id);
        var added = await CorrelationAsync("carb_intakes", id);
        var calculation = await SeedAsync("bolus_calculations", id, added);
        var apart = (await TreatmentsAsync()).Where(t => Number(t, "carbs") == 30).Should().ContainSingle().Subject.GetProperty("_id").GetString();
        (await MealsAsync()).Should().ContainSingle().Which.TotalInsulin.Should().Be(0, "the split hides the insulin");
        var (_, cursor) = await HistoryAsync("treatments", 0);

        await RunAsync();

        (await RowsAsync()).Values.Select(r => r.Correlation).Distinct().Should().Equal(kept);
        (await RowsAsync()).Should().ContainKey(calculation);
        var meal = (await TreatmentsAsync()).Should().ContainSingle().Subject;
        (Number(meal, "insulin"), Number(meal, "carbs")).Should().Be((2, 30));
        meal.GetProperty("_id").GetString().Should().NotBe(apart);
        var page = (await MealsAsync()).Should().ContainSingle().Subject;
        (page.TotalInsulin, page.TotalCarbs).Should().Be((2, 30));

        var (documents, _) = await HistoryAsync("treatments", cursor);
        var sent = documents.Should().ContainSingle(d => !IsDeletion(d)).Subject;
        (Number(sent, "insulin"), Number(sent, "carbs")).Should().Be((2, 30));
        sent.GetProperty("identifier").GetString().Should().Be(meal.GetProperty("_id").GetString());
        // AAPS keeps carbs it holds under the old id only because it passes over a document with neither amount.
        documents.Where(IsDeletion).Should().NotBeEmpty().And.OnlyContain(d => Number(d, "carbs") == null && Number(d, "insulin") == null);
        documents.Where(IsDeletion).Select(d => d.GetProperty("identifier").GetString()).Should().Contain(apart);

        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{apart}")).EnsureSuccessStatusCode();

        (await RowsAsync()).Values.Should().OnlyContain(r => r.Deleted, "the old id of the carbs names the whole meal").And.HaveCount(3);
    }

    [Fact]
    public async Task What_is_not_split_or_not_clear_is_left_as_it_is()
    {
        var (moved, movedMeal, whole, deleted, one, none) = (NewId(), NewId(), NewId(), NewId(), NewId(), NewId());
        await SeedAsync("pump_snapshots", moved, Guid.NewGuid());
        await SeedAsync("aps_snapshots", moved, Guid.NewGuid(), at: _at.AddMinutes(5));
        await SeedAsync("boluses", movedMeal, Guid.NewGuid());
        await SeedAsync("carb_intakes", movedMeal, Guid.NewGuid(), at: _at.AddMinutes(5));
        var group = Guid.NewGuid();
        foreach (var table in new[] { "aps_snapshots", "pump_snapshots", "boluses", "carb_intakes" })
            await SeedAsync(table, whole, group);
        await SeedAsync("device_status_extras", null, Guid.NewGuid());
        await SeedAsync("pump_snapshots", deleted, Guid.NewGuid());
        await SeedAsync("aps_snapshots", deleted, Guid.NewGuid(), deleted: true);
        await SeedAsync("boluses", deleted, Guid.NewGuid(), deleted: true);
        await SeedAsync("carb_intakes", deleted, Guid.NewGuid());
        await SeedAsync("pump_snapshots", one, null);
        await SeedAsync("aps_snapshots", one, Guid.NewGuid());
        await SeedAsync("boluses", none, null);
        await SeedAsync("carb_intakes", none, Guid.NewGuid());
        foreach (var empty in new[] { null, "" })
        {
            await SeedAsync("boluses", empty, Guid.NewGuid());
            await SeedAsync("carb_intakes", empty, Guid.NewGuid());
            await SeedAsync("pump_snapshots", empty, Guid.NewGuid());
            await SeedAsync("aps_snapshots", empty, Guid.NewGuid());
        }
        await PostAsync("/api/v1/treatments", Meal(NewId(), 2, 30, preBolus: 15));
        var before = await RowsAsync();

        var notices = await RunAsync();

        (await RowsAsync()).Should().Equal(before);
        notices.Should().ContainSingle().Which.Should().Contain("joined 0 device statuses").And.Contain("and 0 meals")
            .And.Contain("left apart 1 device statuses and 1 meals with different times");
        (await CountAsync()).Should().Be(2, "only the halves with different times are still split");
    }

    [Fact]
    public async Task A_status_takes_the_id_stored_first_that_no_other_record_holds()
    {
        var (first, second, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (id, allShared) = (NewId(), NewId());
        var pump = await SeedAsync("pump_snapshots", id, first, created: 1);
        var aps = await SeedAsync("aps_snapshots", id, second, created: 2);
        var uploader = await SeedAsync("uploader_snapshots", id, third, created: 3);
        await SeedAsync("temp_basals", NewId(), first, deleted: true);
        await SeedAsync("notes", null, second);
        var (fourth, fifth) = (Guid.NewGuid(), Guid.NewGuid());
        var sharedPump = await SeedAsync("pump_snapshots", allShared, fourth);
        var sharedAps = await SeedAsync("aps_snapshots", allShared, fifth);
        await SeedAsync("sensor_glucose", NewId(), fourth);
        await SeedAsync("profile_activations", NewId(), fifth);

        await RunAsync();

        var rows = await RowsAsync();
        new[] { pump, aps, uploader }.Select(row => rows[row].Correlation).Should().AllBeEquivalentTo(second, "a row with no legacy id is no other record");
        rows[sharedPump].Correlation.Should().Be(rows[sharedAps].Correlation);
        rows[sharedPump].Correlation.Should().NotBe(fourth).And.NotBe(fifth);
        rows[sharedPump].Correlation.ToString()![14].Should().Be('7');
    }

    [Fact]
    public async Task A_join_takes_no_row_from_the_one_of_another_time_it_is_with()
    {
        var id = NewId();
        var held = Guid.NewGuid();
        var pump = await SeedAsync("pump_snapshots", id, Guid.NewGuid(), created: 1);
        var aps = await SeedAsync("aps_snapshots", id, held, created: 2);
        var later = await SeedAsync("uploader_snapshots", id, held, at: _at.AddMinutes(5), created: 3);

        await RunAsync();

        var rows = await RowsAsync();
        new[] { pump, aps, later }.Select(row => rows[row].Correlation).Should().AllBeEquivalentTo(held);
    }

    [Fact]
    public async Task Extras_follow_their_status_by_time_and_stay_where_two_statuses_could_own_them()
    {
        var (kept, replaced, keptToo, unclear) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (id, sharing) = (NewId(), NewId());
        await SeedAsync("pump_snapshots", id, kept, created: 1);
        await SeedAsync("aps_snapshots", id, replaced, created: 2);
        var moving = await SeedAsync("device_status_extras", null, replaced);
        var ofAnotherTime = await SeedAsync("device_status_extras", null, replaced, at: _at.AddMinutes(1));
        var deleted = await SeedAsync("sensor_state_reports", null, replaced, deleted: true);
        await SeedAsync("pump_snapshots", sharing, keptToo, created: 1);
        await SeedAsync("aps_snapshots", sharing, unclear, created: 2);
        await SeedAsync("uploader_snapshots", NewId(), unclear, deleted: true);
        var staying = await SeedAsync("device_status_extras", null, unclear);
        var reportStaying = await SeedAsync("sensor_state_reports", null, unclear);
        var before = await RowsAsync();

        var notices = await RunAsync();

        var rows = await RowsAsync();
        rows[moving].Correlation.Should().Be(kept);
        foreach (var row in new[] { ofAnotherTime, deleted, staying, reportStaying })
            rows[row].Should().Be(before[row]);
        notices.Should().ContainSingle().Which.Should().Contain("joined 2 device statuses (2 snapshots, 1 extras rows")
            .And.Contain("and 2 extras rows and sensor state reports with several owners");
    }

    [Theory]
    [InlineData("boluses", true)]
    [InlineData("carb_intakes", true)]
    [InlineData("boluses", false)]
    [InlineData("carb_intakes", false)]
    public async Task A_meal_whose_id_another_dose_has_stays_split(string table, bool onTheBolus)
    {
        var (ofBolus, ofCarbs, id) = (Guid.NewGuid(), Guid.NewGuid(), NewId());
        await SeedAsync("boluses", id, ofBolus);
        await SeedAsync("carb_intakes", id, ofCarbs);
        await SeedAsync(table, null, onTheBolus ? ofBolus : ofCarbs);
        var before = await RowsAsync();

        var notices = await RunAsync();

        (await RowsAsync()).Should().Equal(before);
        notices.Should().ContainSingle().Which.Should().Contain("1 meals whose correlation id another dose has");
    }

    [Fact]
    public async Task The_rows_sent_with_the_carbs_follow_them_and_those_of_another_record_or_deleted_stay()
    {
        var (ofBolus, ofCarbs, id) = (Guid.NewGuid(), Guid.NewGuid(), NewId());
        var bolus = await SeedAsync("boluses", id, ofBolus);
        List<Guid> moving = [await SeedAsync("carb_intakes", id, ofCarbs)];
        List<Guid> staying = [bolus, await SeedAsync("carb_intakes", null, ofCarbs, deleted: true)];
        foreach (var table in Companions)
        {
            moving.Add(await SeedAsync(table, id, ofCarbs));
            moving.Add(await SeedAsync(table, null, ofCarbs));
            staying.Add(await SeedAsync(table, NewId(), ofCarbs));
            staying.Add(await SeedAsync(table, null, ofCarbs, deleted: true));
        }
        var before = await RowsAsync();

        await RunAsync();

        var rows = await RowsAsync();
        foreach (var row in moving)
        {
            rows[row].Correlation.Should().Be(ofBolus);
            rows[row].Stamp.Should().BeAfter(before[row].Stamp, "a history client reads the row again");
        }
        foreach (var row in staying)
            rows[row].Should().Be(before[row]);
    }

    [Fact]
    public async Task A_uuid_in_another_case_is_the_same_legacy_id()
    {
        var id = Guid.NewGuid().ToString();
        var kept = Guid.NewGuid();
        await SeedAsync("pump_snapshots", id.ToUpperInvariant(), kept, created: 1);
        await SeedAsync("aps_snapshots", id, Guid.NewGuid(), created: 2);
        await SeedAsync("boluses", id.ToUpperInvariant(), kept);
        await SeedAsync("carb_intakes", id, Guid.NewGuid());

        await RunAsync();

        (await RowsAsync()).Values.Select(r => r.Correlation).Distinct().Should().Equal(kept);
    }

    [Fact]
    public async Task Carbs_that_two_boluses_could_be_with_stay_apart()
    {
        var id = Guid.NewGuid().ToString();
        await SeedAsync("boluses", id.ToUpperInvariant(), Guid.NewGuid());
        await SeedAsync("boluses", id, Guid.NewGuid());
        await SeedAsync("carb_intakes", id, Guid.NewGuid());
        var before = await RowsAsync();

        await RunAsync();

        (await RowsAsync()).Should().Equal(before);
    }

    [Fact]
    public async Task Each_tenant_is_joined_alone_when_two_hold_the_same_legacy_id()
    {
        var other = Guid.CreateVersion7();
        await using (var conn = await OpenPostgresAsync())
            await conn.SeedTenantAsync(other);
        var (id, split) = (NewId(), NewId());
        var pump = await SeedAsync("pump_snapshots", id, Guid.NewGuid());
        var aps = await SeedAsync("aps_snapshots", id, Guid.NewGuid(), tenant: other);
        var bolus = await SeedAsync("boluses", id, Guid.NewGuid());
        var carbs = await SeedAsync("carb_intakes", id, Guid.NewGuid(), tenant: other);
        var before = await RowsAsync();
        var kept = new Dictionary<Guid, Guid>();
        foreach (var tenant in new[] { Fixture.TenantId, other })
        {
            kept[tenant] = Guid.NewGuid();
            await SeedAsync("boluses", split, kept[tenant], tenant: tenant);
            await SeedAsync("carb_intakes", split, Guid.NewGuid(), tenant: tenant);
        }

        (await RunAsync()).Should().HaveCount(2);

        var rows = await RowsAsync();
        foreach (var row in new[] { pump, aps, bolus, carbs })
            rows[row].Should().Be(before[row]);
        foreach (var (tenant, correlation) in kept)
            rows.Values.Count(r => r.Tenant == tenant && r.Correlation == correlation).Should().Be(2);
    }

    [Fact]
    public async Task Changed_rows_are_stamped_a_group_to_a_millisecond_and_a_second_run_changes_nothing()
    {
        var count = NocturneDbContext.SystemTimestampGroupSize + 1;
        foreach (var (table, columns, amounts) in new[] { ("boluses", "insulin, automatic", "2, false"), ("carb_intakes", "carbs", "30") })
        {
            await ExecuteAsync(
                $"""
                INSERT INTO {table} (id, {columns}, tenant_id, legacy_id, correlation_id, "timestamp", sys_updated_at)
                SELECT gen_random_uuid(), {amounts}, @tenant, 'meal-' || n, gen_random_uuid(), @at + n * interval '1 minute', @at
                FROM generate_series(1, @count) n
                """,
                ("tenant", Fixture.TenantId), ("at", _at), ("count", count));
        }

        await RunAsync();

        var rows = await RowsAsync();
        rows.Values.Where(r => r.Table == "carb_intakes").GroupBy(r => r.Stamp).OrderBy(g => g.Key).Select(g => g.Count())
            .Should().Equal(count - 1, 1);
        rows.Values.Where(r => r.Table == "boluses").Should().OnlyContain(r => r.Stamp == _at, "a bolus keeps its id");
        (await CountAsync()).Should().Be(0);

        (await RunAsync()).Should().BeEmpty();

        (await RowsAsync()).Should().Equal(rows);
    }

    [Fact]
    public async Task The_batch_repair_that_runs_afterwards_leaves_a_joined_group_whole()
    {
        var (shared, id, other) = (Guid.NewGuid(), NewId(), NewId());
        var ofCarbs = Guid.NewGuid();
        List<Guid> meal =
        [
            await SeedAsync("boluses", id, shared), await SeedAsync("bg_checks", id, shared),
            await SeedAsync("carb_intakes", id, ofCarbs), await SeedAsync("bolus_calculations", null, ofCarbs),
        ];
        List<Guid> staying = [await SeedAsync("notes", other, shared), await SeedAsync("notes", null, shared)];
        await SeedAsync("pump_snapshots", id, Guid.NewGuid());
        await SeedAsync("aps_snapshots", id, Guid.NewGuid());
        await RunAsync();
        var joined = await RowsAsync();
        meal.Select(row => joined[row].Correlation).Distinct().Should().ContainSingle().Which.Should().NotBe(shared);
        staying.Should().OnlyContain(row => joined[row].Correlation == shared);

        await using (var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false), "job:test"))
            (await scope.ServiceProvider.GetRequiredService<ICorrelationIdRepair>().RepairAsync()).Batches.Should().Be(0);

        (await RowsAsync()).Should().Equal(joined);
        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_meal_whose_bolus_a_connector_linked_to_another_record_keeps_the_id_of_the_bolus()
    {
        var (linked, id) = (Guid.NewGuid(), "glooko_" + NewId());
        await SeedAsync("boluses", id, linked);
        await SeedAsync("notes", "glooko_" + NewId(), linked);
        await SeedAsync("carb_intakes", id, Guid.NewGuid());

        await RunAsync();

        (await RowsAsync()).Values.Should().OnlyContain(r => r.Correlation == linked);
    }

    private sealed record Row(string Table, Guid Tenant, Guid? Correlation, DateTime Stamp, bool Deleted);

    private static string NewId() => Guid.NewGuid().ToString("N")[..24];

    private static DateTime ThreeDaysAgo()
    {
        var now = DateTime.UtcNow.AddDays(-3);
        return new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }

    private string Iso => _at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private object Meal(string id, double insulin, double carbs, int? preBolus = null) =>
        new { _id = id, eventType = "Meal Bolus", insulin, carbs, preBolus, created_at = Iso, enteredBy = "test" };

    private Task PostStatusAsync(string id) => PostAsync("/api/v1/devicestatus", new
    {
        _id = id,
        created_at = Iso,
        device = "openaps://rig",
        openaps = new { iob = new { iob = 1.2, timestamp = Iso } },
        pump = new { reservoir = 100, clock = Iso },
        uploader = new { battery = 80 },
        xdripjs = new { state = 6, stateString = "OK" },
    });

    private async Task PostAsync(string path, object body)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync(path, body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private Task SplitAsync(string table, string legacyId) =>
        ExecuteAsync($"UPDATE {table} SET correlation_id = gen_random_uuid() WHERE legacy_id = @id", ("id", legacyId));

    private Task StoredFirstAsync(string table, string legacyId) =>
        ExecuteAsync($"UPDATE {table} SET sys_created_at = sys_created_at - interval '1 day' WHERE legacy_id = @id", ("id", legacyId));

    /// <summary>Stores a row with the columns the migration reads. <paramref name="created"/> orders the rows of a group.</summary>
    private async Task<Guid> SeedAsync(
        string table, string? legacyId, Guid? correlation, DateTime? at = null, bool deleted = false, int created = 0, Guid? tenant = null)
    {
        var id = Guid.CreateVersion7();
        var columns = new Dictionary<string, object>
        {
            ["id"] = id,
            ["tenant_id"] = tenant ?? Fixture.TenantId,
            [table is "temp_basals" or "profile_activations" ? "start_timestamp" : "timestamp"] = at ?? _at,
            ["sys_created_at"] = _at.AddHours(created),
            ["sys_updated_at"] = _at,
        };
        if (correlation is { } group)
            columns["correlation_id"] = group;
        if (legacyId is not null)
            columns["legacy_id"] = legacyId;
        if (deleted)
            columns["deleted_at"] = _at;
        foreach (var (column, value) in table switch
        {
            "aps_snapshots" => [("aps_system", "OpenAps"), ("enacted", false)],
            "boluses" => [("insulin", 2.0), ("automatic", false)],
            "sensor_glucose" => [("mgdl", 100.0)],
            "carb_intakes" => [("carbs", 30.0)],
            "bg_checks" => [("glucose", 100.0)],
            "notes" => [("text", "note"), ("is_announcement", false)],
            "temp_basals" => [("origin", "Algorithm")],
            "profile_activations" =>
            [
                ("phase", "Start"), ("origin", "Manual"), ("base_profile_name", "Day"), ("percentage", 100),
                ("timeshift_ms", 0L), ("snapshot_is_customized", false),
            ],
            "device_events" => [("event_type", "SiteChange")],
            "sensor_state_reports" => [("reported_field", "xdripjs"), ("reported_value", "6")],
            _ => ((string, object)[])[],
        })
            columns[column] = value;
        await ExecuteAsync(
            $"INSERT INTO {table} ({string.Join(", ", columns.Keys.Select(c => $"\"{c}\""))}) VALUES ({string.Join(", ", columns.Keys.Select(c => "@" + c))})",
            [.. columns.Select(c => (c.Key, c.Value))]);
        return id;
    }

    /// <summary>Runs the migration's SQL and returns its notices.</summary>
    private async Task<List<string>> RunAsync()
    {
        var notices = new List<string>();
        await using (var conn = new NpgsqlConnection(Fixture.MigratorConnectionString))
        {
            await conn.OpenAsync();
            conn.Notice += (_, args) => notices.Add(args.Notice.MessageText);
            await conn.ExecuteAsync(JoinSplitStatusesAndMeals.JoinSql);
        }
        await ClearCachesAsync();
        return notices;
    }

    private Task ClearCachesAsync() => ApiIntegrationTestFixture.ClearApiCachesAsync(Fixture.Services, Fixture.TenantId);

    private async Task<Dictionary<Guid, Row>> RowsAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var rows = await conn.QueryAsync(
            string.Join(" UNION ALL ", Tables.Select(table =>
                $"SELECT id, '{table}', tenant_id, correlation_id, sys_updated_at, deleted_at IS NOT NULL FROM {table}")),
            r => (Id: r.GetGuid(0), Row: new Row(
                r.GetString(1), r.GetGuid(2), r.IsDBNull(3) ? null : r.GetGuid(3), r.GetDateTime(4), r.GetBoolean(5))));
        return rows.OrderBy(r => r.Id).ToDictionary(r => r.Id, r => r.Row);
    }

    private async Task<Guid> CorrelationAsync(string table, string legacyId)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<Guid>($"SELECT correlation_id FROM {table} WHERE legacy_id = @id", ("id", legacyId));
    }

    private async Task<long> CountAsync()
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<long>(CountSql);
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(sql, parameters);
    }

    private string Since => _at.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private async Task<List<JsonElement>> V1StatusesAsync() =>
        [.. (await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v1/devicestatus.json?count=10&find[created_at][$gte]={Since}")).EnumerateArray()];

    private async Task<List<JsonElement>> TreatmentsAsync() =>
        [.. (await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v1/treatments.json?count=10&find[created_at][$gte]={Since}")).EnumerateArray()];

    private Task<IReadOnlyList<MealEvent>> MealsAsync() =>
        WithTenantScopeAsync(sp => sp.GetRequiredService<IMealReadService>().GetMealsAsync(_at.AddHours(-1), _at.AddHours(1), null));

    private async Task<(List<JsonElement> Documents, long Cursor)> HistoryAsync(string collection, long since)
    {
        await SettleHistoryAsync();
        var response = await AuthenticatedClient.GetAsync($"/api/v3/{collection}/history/{since}?limit=100");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return ([.. body.GetProperty("result").EnumerateArray()],
            long.Parse(CursorPattern().Match(response.Headers.ETag!.ToString()).Groups[1].Value, CultureInfo.InvariantCulture));
    }

    [GeneratedRegex(@"(\d+)")]
    private static partial Regex CursorPattern();

    private static bool IsDeletion(JsonElement document) =>
        document.TryGetProperty("isValid", out var valid) && valid.ValueKind == JsonValueKind.False;

    private static double? Number(JsonElement document, string name) =>
        document.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}
