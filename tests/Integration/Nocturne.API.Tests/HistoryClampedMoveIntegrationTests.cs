using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A credential limited to 24 hours writes a stored record with another time. One the clamp hides cannot be moved
/// into the window, where the credential would read the ids it is stored under, however the write names it. One the
/// clamp shows can be moved out of it.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class HistoryClampedMoveIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Boluses = "/api/v4/insulin/boluses";
    private const string LiveBolusAt = "SELECT \"timestamp\" FROM boluses WHERE sync_identifier = @key AND deleted_at IS NULL";
    private const string StoredTime = "SELECT \"timestamp\" FROM {0} WHERE legacy_id = @key AND deleted_at IS NULL";

    [Fact]
    public async Task A_v4_create_by_the_sync_key_of_a_hidden_record_that_would_move_it_into_the_window_is_refused()
    {
        var at = DaysAgo(3);
        var (legacyId, sync) = (NewId(), NewId());
        await SeedBolusAsync(at, legacyId, sync);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var response = await clamped.PostAsJsonAsync(Boluses, Bolus(DateTime.UtcNow.AddHours(-1), sync));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await ColumnAsync<DateTime>(LiveBolusAt, sync)).Should().Equal(at);
        (await clamped.GetStringAsync($"{Boluses}?limit=1000")).Should().NotContain(legacyId);
        (await clamped.GetStringAsync("/api/v1/treatments?count=1000")).Should().NotContain(legacyId);

        (await clamped.PostAsJsonAsync(Boluses, Bolus(at, sync))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_v4_bulk_create_leaves_out_the_record_that_would_move_a_hidden_one_and_stores_the_rest()
    {
        var at = DaysAgo(3);
        var (hidden, added) = (NewId(), NewId());
        await SeedBolusAsync(at, NewId(), hidden);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var recent = DateTime.UtcNow.AddHours(-1);

        var mixed = await clamped.PostAsJsonAsync($"{Boluses}/bulk", new[] { Bolus(recent, hidden), Bolus(recent, added) });
        var alone = await clamped.PostAsJsonAsync($"{Boluses}/bulk", new[] { Bolus(recent, hidden) });

        mixed.StatusCode.Should().Be(HttpStatusCode.Created, await mixed.Content.ReadAsStringAsync());
        JsonNode.Parse(await mixed.Content.ReadAsStringAsync())!.AsArray()
            .Should().ContainSingle().Which!["syncIdentifier"]!.GetValue<string>().Should().Be(added);
        alone.StatusCode.Should().Be(HttpStatusCode.Conflict, await alone.Content.ReadAsStringAsync());
        (await ColumnAsync<DateTime>(LiveBolusAt, hidden)).Should().Equal(at);
        (await ColumnAsync<DateTime>(LiveBolusAt, added)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_v4_temp_basal_bulk_leaves_out_the_span_that_would_move_a_hidden_one()
    {
        var at = DaysAgo(3);
        var (hidden, added) = (NewId(), NewId());
        await ExecuteAsync(
            """
            INSERT INTO temp_basals (id, tenant_id, legacy_id, data_source, sync_identifier, rate, origin, start_timestamp, end_timestamp)
            VALUES (@id, @tenant, @legacy, 'aaps', @key, 1, 'Manual', @at, @at + interval '30 minutes')
            """,
            hidden, ("id", Guid.CreateVersion7()), ("legacy", NewId()), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        object Basal(string sync) => new
        {
            timestamp = DateTimeOffset.UtcNow.AddHours(-1),
            endTimestamp = DateTimeOffset.UtcNow.AddMinutes(-40),
            rate = 0.5,
            dataSource = "aaps",
            syncIdentifier = sync,
        };

        var mixed = await clamped.PostAsJsonAsync("/api/v4/insulin/temp-basals/bulk", new[] { Basal(hidden), Basal(added) });
        var alone = await clamped.PostAsJsonAsync("/api/v4/insulin/temp-basals/bulk", new[] { Basal(hidden) });

        mixed.StatusCode.Should().Be(HttpStatusCode.Created, await mixed.Content.ReadAsStringAsync());
        alone.StatusCode.Should().Be(HttpStatusCode.Conflict, await alone.Content.ReadAsStringAsync());
        const string starts = "SELECT start_timestamp FROM temp_basals WHERE sync_identifier = @key AND deleted_at IS NULL";
        (await ColumnAsync<DateTime>(starts, hidden)).Should().Equal(at);
        (await ColumnAsync<DateTime>(starts, added)).Should().ContainSingle();
    }

    [Theory]
    [InlineData("boluses", "insulin, automatic", "2, false")]
    [InlineData("carb_intakes", "carbs", "20")]
    public async Task A_meal_whose_one_half_would_move_a_hidden_record_stores_neither(string table, string columns, string values)
    {
        var at = DaysAgo(3);
        var sync = NewId();
        await ExecuteAsync(
            $"""
            INSERT INTO {table} (id, tenant_id, legacy_id, data_source, sync_identifier, {columns}, "timestamp")
            VALUES (@id, @tenant, @legacy, 'aaps', @key, {values}, @at)
            """,
            sync, ("id", Guid.CreateVersion7()), ("legacy", NewId()), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var response = await clamped.PostAsJsonAsync("/api/v4/nutrition/meals", new
        {
            timestamp = DateTimeOffset.UtcNow.AddHours(-1),
            insulin = 3.0,
            carbs = 30.0,
            dataSource = "aaps",
            syncIdentifier = sync,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        foreach (var half in new[] { "boluses", "carb_intakes" })
            (await ColumnAsync<DateTime>($"SELECT \"timestamp\" FROM {half} WHERE sync_identifier = @key AND deleted_at IS NULL", sync))
                .Should().Equal(half == table ? [at] : Array.Empty<DateTime>());
    }

    /// <summary>
    /// The treatment is new, and only its carbs' sync key names a hidden record. Its bolus would count without them.
    /// </summary>
    [Fact]
    public async Task A_v1_treatment_under_a_new_id_whose_carbs_would_move_a_hidden_record_stores_no_part()
    {
        var at = DaysAgo(3);
        var (id, sync) = (NewId(), NewId());
        await ExecuteAsync(
            """
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, sync_identifier, carbs, "timestamp")
            VALUES (@id, @tenant, @legacy, 'aaps', @key, 20, @at)
            """,
            sync, ("id", Guid.CreateVersion7()), ("legacy", NewId()), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new
            {
                _id = id, eventType = "Meal Bolus", insulin = 2.0, carbs = 25.0, syncIdentifier = sync, data_source = "aaps",
                created_at = Iso(DateTime.UtcNow.AddHours(-1)),
            },
        });

        (await ColumnAsync<DateTime>("SELECT \"timestamp\" FROM carb_intakes WHERE sync_identifier = @key AND deleted_at IS NULL", sync))
            .Should().Equal(at);
        (await ColumnAsync<DateTime>(string.Format(CultureInfo.InvariantCulture, StoredTime, "boluses"), id)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_that_would_move_a_hidden_reading_into_the_window_is_refused_and_the_rest_of_its_batch_is_stored()
    {
        var at = DaysAgo(3);
        var (hidden, added) = (NewId(), NewId());
        object Entry(string id, DateTime when, int sgv) => new
        {
            _id = id,
            type = "sgv",
            sgv,
            date = new DateTimeOffset(when).ToUnixTimeMilliseconds(),
            dateString = Iso(when),
            device = "move-test",
        };
        await PostAsync(AuthenticatedClient, "/api/v1/entries", new[] { Entry(hidden, at, 110) });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var recent = DateTime.UtcNow.AddMinutes(-93);

        var answer = await PostAsync(clamped, "/api/v1/entries", new[] { Entry(hidden, recent, 120), Entry(added, recent.AddMinutes(-7), 130) });

        JsonNode.Parse(answer)!.AsArray().Should().HaveCount(2, "a shorter answer is retried forever");
        var times = string.Format(CultureInfo.InvariantCulture, StoredTime, "sensor_glucose");
        (await ColumnAsync<DateTime>(times, hidden)).Should().Equal(at);
        (await ColumnAsync<DateTime>(times, added)).Should().ContainSingle();
    }

    /// <summary>The hidden status holds no pump part, so writing the rest of the status would store one apart from its group.</summary>
    [Fact]
    public async Task A_device_status_that_would_move_a_hidden_one_into_the_window_is_refused_whole_and_the_rest_of_its_batch_is_stored()
    {
        var at = DaysAgo(3);
        var (hidden, added) = (NewId(), NewId());
        Dictionary<string, object> Status(string id, DateTime when) => new()
        {
            ["_id"] = id,
            ["created_at"] = Iso(when),
            ["mills"] = new DateTimeOffset(when).ToUnixTimeMilliseconds(),
            ["device"] = "move-test",
            ["uploader"] = new { battery = 80 },
        };
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", Status(hidden, at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var recent = DateTime.UtcNow.AddHours(-1);
        var moved = Status(hidden, recent);
        moved["pump"] = new { clock = Iso(recent), reservoir = 100.0 };

        await PostAsync(clamped, "/api/v1/devicestatus", new[] { moved, Status(added, recent) });

        (await ColumnAsync<DateTime>(string.Format(CultureInfo.InvariantCulture, StoredTime, "uploader_snapshots"), hidden)).Should().Equal(at);
        (await ColumnAsync<DateTime>(string.Format(CultureInfo.InvariantCulture, StoredTime, "pump_snapshots"), hidden)).Should().BeEmpty();
        (await ColumnAsync<DateTime>(string.Format(CultureInfo.InvariantCulture, StoredTime, "uploader_snapshots"), added)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_v3_batch_of_statuses_answers_the_one_that_would_move_a_hidden_one_as_refused()
    {
        var (hidden, added) = (NewId(), NewId());
        object Status(string id, DateTime when) => new
        {
            identifier = id,
            app = "it",
            device = "move-test",
            date = new DateTimeOffset(when).ToUnixTimeMilliseconds(),
            uploader = new { battery = 80 },
        };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v3/devicestatus", Status(hidden, DaysAgo(3))))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var recent = DateTime.UtcNow.AddHours(-1);

        var response = await clamped.PostAsJsonAsync("/api/v3/devicestatus", new[] { Status(hidden, recent), Status(added, recent) });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var answered = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!.AsArray();
        answered.Should().HaveCount(2);
        answered[0]!["nocturneError"].Should().NotBeNull("the status of the hidden one was not stored");
        answered[1]!["identifier"]!.GetValue<string>().Should().Be(added);
        answered[1]!["nocturneError"].Should().BeNull();
    }

    /// <summary>
    /// The override the clamp hides runs into the window once the override that ended it goes. The credential
    /// then reads it, but not its source: not from a read, and not by adding a dose under its id, which would take the
    /// key of the record it joins.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hidden_span_that_a_delete_or_a_retype_brings_into_the_window_is_read_without_its_source(bool retype)
    {
        var at = DaysAgo(3);
        var (hidden, superseder, source) = (NewId(), NewId(), $"stored-{NewId()}");
        await ExecuteAsync(
            """
            INSERT INTO state_spans (id, tenant_id, original_id, category, state, source, start_timestamp, end_timestamp, superseded_by_id, metadata)
            VALUES (@superseder, @tenant, @supersederKey, 'Override', 'Custom', 'loop', @at + interval '1 day', NULL, NULL, '{"collection":"treatments"}'),
                   (@id, @tenant, @key, 'Override', 'Custom', @source, @at, @at + interval '1 day', @superseder, '{"collection":"treatments"}')
            """,
            hidden, ("id", Guid.CreateVersion7()), ("superseder", Guid.CreateVersion7()), ("supersederKey", superseder), ("source", source), ("at", at));
        // The year overview counts days in the zone of the tenant's profile.
        await PostAsync(AuthenticatedClient, "/api/v1/profile", new
        {
            defaultProfile = "Default",
            startDate = "2024-01-01T00:00:00.000Z",
            units = "mg/dl",
            store = new Dictionary<string, object> { ["Default"] = new { dia = 4, timezone = "UTC", units = "mg/dl" } },
        });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        (await clamped.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().NotContain(hidden);

        if (retype)
            await PostAsync(clamped, "/api/v1/treatments", new[] { new { _id = superseder, eventType = "Note", notes = "re-typed", created_at = Iso(DateTime.UtcNow.AddHours(-1)) } });
        else
            (await clamped.DeleteAsync($"/api/v4/state-spans/{superseder}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await clamped.GetStringAsync($"/api/v4/state-spans/{hidden}")).Should().Contain(hidden).And.NotContain(source);
        await ReadsNoneAsync();
        (await AuthenticatedClient.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().Contain(source);
        var summary = $"/api/v4/year-overview/daily-summary?year={at.Year}";
        (await clamped.GetStringAsync(summary)).Should().Contain("StateSpans", "the span itself is counted");
        (await clamped.GetStringAsync($"{summary}&dataSources={source}")).Should().NotContain("StateSpans");
        (await AuthenticatedClient.GetStringAsync($"{summary}&dataSources={source}")).Should().Contain("StateSpans");

        await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new { _id = hidden, eventType = "Correction Bolus", insulin = 1.0, created_at = Iso(DateTime.UtcNow.AddHours(-1)) },
        });
        (await ColumnAsync<Guid>("SELECT id FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", hidden)).Should().ContainSingle();
        await ReadsNoneAsync();

        async Task ReadsNoneAsync()
        {
            foreach (var path in new[]
            {
                "/api/v4/state-spans?limit=1000", "/api/v4/state-spans/overrides?limit=1000",
                "/api/v1/treatments?count=1000", "/api/v3/treatments?limit=1000", "/api/v4/insulin/boluses?limit=1000",
                "/api/v4/year-overview/years",
            })
            {
                var response = await clamped.GetAsync(path);
                (await response.Content.ReadAsStringAsync()).Should().NotContain(source, "{0} is read by the clamped credential", path);
                response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            }
        }
    }

    /// <summary>
    /// A suspension the clamp shows covers a suspend it hides, of another source. A late resume between them cuts the
    /// suspension, and the hidden suspend opens a span of its own that ends in the window. A status says its pump clock,
    /// which here starts that span in the window too.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_span_that_a_late_resume_opens_from_a_hidden_record_is_read_without_its_source(bool treatments)
    {
        var hidden = $"stored-{NewId()}";
        var path = treatments ? "/api/v1/treatments" : "/api/v4/device-status/pump";
        object Said(double hoursAgo, bool suspended, string source, double clockAhead = 0)
        {
            var at = DateTime.UtcNow.AddHours(-hoursAgo);
            return treatments
                ? new { _id = NewId(), eventType = suspended ? "Pump Suspend" : "Pump Resume", created_at = Iso(at), app = source, data_source = source }
                : new { timestamp = Iso(at), clock = Iso(at.AddHours(clockAhead)), device = source, dataSource = source, syncIdentifier = NewId(), suspended, pumpMode = suspended ? "Manual" : source == "late" ? "Limited" : "Automatic" };
        }
        foreach (var said in new[] { Said(30, true, "first"), Said(2, false, "first"), Said(26, true, hidden, clockAhead: 3) })
            (await AuthenticatedClient.PostAsJsonAsync(path, new[] { said })).IsSuccessStatusCode.Should().BeTrue();
        // The snapshots and their spans commit separately, so a mode's span can be missing.
        await ExecuteAsync("DELETE FROM state_spans WHERE state = 'Manual' AND source = @key", "first");
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        (await clamped.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().NotContain(hidden);

        (await clamped.PostAsJsonAsync(path, new[] { Said(27, false, "late") })).IsSuccessStatusCode.Should().BeTrue();

        const string opened = "SELECT state FROM state_spans WHERE source = @key AND end_timestamp > now() - interval '1 day' AND deleted_at IS NULL ORDER BY state";
        (await ColumnAsync<string>(opened, hidden)).Should().Equal(treatments ? ["Suspended"] : ["Manual", "Suspended"]);
        var read = await clamped.GetStringAsync("/api/v4/state-spans?limit=1000");
        read.Should().Contain("Suspended").And.NotContain(hidden);
        (await AuthenticatedClient.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().Contain(hidden);
    }

    public enum Dropped
    {
        SuspendOverASuspend,
        SuspendOverAStatus,
        Resume,
    }

    /// <summary>
    /// A clamped writer re-types a pump event at its own time, before the window. Without the suspend, what its
    /// suspension covered opens a span. Without the resume, the hidden suspension runs on to the next one, in the window.
    /// </summary>
    [Theory]
    [InlineData(Dropped.SuspendOverASuspend)]
    [InlineData(Dropped.SuspendOverAStatus)]
    [InlineData(Dropped.Resume)]
    public async Task A_span_that_a_retyped_pump_event_brings_into_the_window_is_read_without_its_source(Dropped dropped)
    {
        var (hidden, retyped) = ($"stored-{NewId()}", NewId());
        var start = DateTime.UtcNow.AddHours(-30);
        object Event(string id, string type, double after, string source) =>
            new { _id = id, eventType = type, created_at = Iso(start.AddHours(after)), app = source, data_source = source };
        Task StoreAsync(object treatment) => PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { treatment });
        await StoreAsync(Event(dropped == Dropped.Resume ? NewId() : retyped, "Pump Suspend", 0, dropped == Dropped.Resume ? hidden : "first"));
        if (dropped == Dropped.Resume)
            await StoreAsync(Event(retyped, "Pump Resume", 2, "first"));
        await StoreAsync(Event(NewId(), "Pump Resume", 28, "first"));
        if (dropped == Dropped.SuspendOverASuspend)
            await StoreAsync(Event(NewId(), "Pump Suspend", 4, hidden));
        if (dropped == Dropped.SuspendOverAStatus)
            (await AuthenticatedClient.PostAsJsonAsync("/api/v4/device-status/pump", new[]
            {
                new { timestamp = Iso(start.AddHours(4)), clock = Iso(start.AddHours(4)), device = hidden, dataSource = hidden, syncIdentifier = NewId(), suspended = true },
            })).IsSuccessStatusCode.Should().BeTrue();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        (await clamped.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().NotContain(hidden);

        await PostAsync(clamped, "/api/v1/treatments", new[] { new { _id = retyped, eventType = "Note", notes = "re-typed", created_at = Iso(start.AddHours(dropped == Dropped.Resume ? 2 : 0)) } });

        (await ColumnAsync<DateTime?>("SELECT end_timestamp FROM state_spans WHERE source = @key AND deleted_at IS NULL", hidden))
            .Should().ContainSingle().Which.Should().BeCloseTo(start.AddHours(28), TimeSpan.FromSeconds(1));
        (await clamped.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().Contain("Suspended").And.NotContain(hidden);
        (await AuthenticatedClient.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().Contain(hidden);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_record_the_clamp_shows_can_be_moved_before_the_window(bool put)
    {
        var sync = NewId();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var created = await clamped.PostAsJsonAsync(Boluses, Bolus(DateTime.UtcNow.AddHours(-1), sync));
        var id = JsonNode.Parse(await created.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        var before = DaysAgo(2);

        var response = put
            ? await clamped.PutAsJsonAsync($"{Boluses}/{id}", Bolus(before, sync))
            : await clamped.PostAsJsonAsync(Boluses, Bolus(before, sync));

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await ColumnAsync<DateTime>(LiveBolusAt, sync)).Should().Equal(before);
        (await clamped.GetAsync($"{Boluses}/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static object Bolus(DateTime at, string sync) => new
    {
        timestamp = new DateTimeOffset(at),
        insulin = 1.5,
        dataSource = "aaps",
        syncIdentifier = sync,
    };

    private Task SeedBolusAsync(DateTime at, string legacyId, string sync) => ExecuteAsync(
        """
        INSERT INTO boluses (id, tenant_id, legacy_id, data_source, sync_identifier, correlation_id, insulin, automatic, "timestamp")
        VALUES (@id, @tenant, @legacy, 'aaps', @key, @group, 2, false, @at)
        """,
        sync, ("id", Guid.CreateVersion7()), ("legacy", legacyId), ("group", Guid.CreateVersion7()), ("at", at));

    private static string NewId() => Guid.NewGuid().ToString("N")[..24];

    private static DateTime DaysAgo(int days)
    {
        var then = DateTime.UtcNow.AddDays(-days);
        return new DateTime(then.Ticks - then.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static async Task<string> PostAsync(HttpClient client, string path, object body)
    {
        var response = await client.PostAsJsonAsync(path, body);
        var answer = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, answer);
        return answer;
    }

    private async Task<List<T>> ColumnAsync<T>(string sql, object key)
    {
        await using var conn = await TenantConnectionAsync();
        return await conn.QueryAsync(sql, reader => reader.GetFieldValue<T>(0), ("key", key));
    }

    private async Task ExecuteAsync(string sql, object key, params (string Name, object Value)[] parameters)
    {
        await using var conn = await TenantConnectionAsync();
        await conn.ExecuteAsync(sql, [("key", key), ("tenant", Fixture.TenantId), .. parameters]);
    }

    private async Task<NpgsqlConnection> TenantConnectionAsync()
    {
        var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return conn;
    }
}
