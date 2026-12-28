using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A form that lost the answer to a create sends the create again with the id it chose. The record the
/// first request stored is the one the second request writes, for every kind the entry dialog creates.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class RepeatedCreateIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    /// <summary>Each kind: its route, a field of it, and the value of that field in the first and the second request.</summary>
    private static readonly Dictionary<string, (string Route, string Field, JsonNode First, JsonNode Second, JsonObject Others)> Kinds = new()
    {
        ["bolus"] = ("/api/v4/insulin/boluses", "insulin", 4.0, 5.0, []),
        ["carbs"] = ("/api/v4/nutrition/carbs", "carbs", 40.0, 50.0, []),
        ["basalInjection"] = ("/api/v4/insulin/basal-injections", "units", 14.0, 15.0, []),
        ["bgCheck"] = ("/api/v4/observations/bg-checks", "glucose", 110.0, 120.0, new() { ["units"] = "MgDl", ["glucoseType"] = "Finger" }),
        ["note"] = ("/api/v4/observations/notes", "text", "first", "second", []),
        ["deviceEvent"] = ("/api/v4/observations/device-events", "notes", "first", "second", new() { ["eventType"] = "SiteChange" }),
    };

    public static TheoryData<string> AllKinds => [.. Kinds.Keys];

    private static readonly DateTime At = DateTime.UtcNow.AddHours(-2);

    private static JsonObject Body(string kind, Guid id, bool second = false)
    {
        var (_, field, first, next, rest) = Kinds[kind];
        var body = (JsonObject)rest.DeepClone();
        body["recordId"] = id;
        body["isRepeat"] = second;
        body["timestamp"] = At;
        body[field] = (second ? next : first).DeepClone();
        return body;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string kind, JsonObject body) =>
        client.PostAsJsonAsync(Kinds[kind].Route, body);

    private static async Task<JsonObject> OkAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{(int)response.StatusCode}: {text}");
        return JsonNode.Parse(text)!.AsObject();
    }

    private async Task<List<JsonNode>> StoredAsync(string kind) =>
        [.. (await OkAsync(await AuthenticatedClient.GetAsync(Kinds[kind].Route)))["data"]!.AsArray().Select(r => r!)];

    private static void AssertHolds(string kind, JsonNode stored, JsonNode value) =>
        JsonNode.DeepEquals(stored[Kinds[kind].Field], JsonNode.Parse(value.ToJsonString())).Should().BeTrue(stored.ToJsonString());

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task A_first_request_that_arrives_after_its_repeat_does_not_put_the_old_values_back(string kind)
    {
        var id = Guid.NewGuid();
        await OkAsync(await SendAsync(AuthenticatedClient, kind, Body(kind, id, second: true)));

        await OkAsync(await SendAsync(AuthenticatedClient, kind, Body(kind, id)));

        AssertHolds(kind, (await StoredAsync(kind)).Should().ContainSingle().Subject, Kinds[kind].Second);
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task A_create_sent_again_with_its_id_writes_the_record_it_stored(string kind)
    {
        var id = Guid.NewGuid();
        var first = await OkAsync(await SendAsync(AuthenticatedClient, kind, Body(kind, id)));

        await OkAsync(await SendAsync(AuthenticatedClient, kind, Body(kind, id, second: true)));

        var stored = (await StoredAsync(kind)).Should().ContainSingle().Subject;
        stored["id"]!.GetValue<Guid>().Should().Be(id);
        AssertHolds(kind, stored, Kinds[kind].Second);
        stored["dataSource"]?.GetValue<string>().Should().BeNull("a record from a form is a person's own");
        stored["correlationId"]?.GetValue<Guid?>().Should().Be(
            first["correlationId"]?.GetValue<Guid?>(), "a repeat that names no group leaves the record in its own");
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task Creates_of_one_id_at_the_same_time_store_one_record(string kind)
    {
        var id = Guid.NewGuid();

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(i => SendAsync(AuthenticatedClient, kind, Body(kind, id, second: i == 5))));

        foreach (var response in responses)
            await OkAsync(response);
        AssertHolds(kind, (await StoredAsync(kind)).Should().ContainSingle().Subject, Kinds[kind].Second);
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task A_create_with_the_id_of_a_deleted_record_is_refused(string kind)
    {
        var id = Guid.NewGuid();
        await OkAsync(await SendAsync(AuthenticatedClient, kind, Body(kind, id)));
        (await AuthenticatedClient.DeleteAsync($"{Kinds[kind].Route}/{id}")).EnsureSuccessStatusCode();

        var again = await SendAsync(AuthenticatedClient, kind, Body(kind, id, second: true));

        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StoredAsync(kind)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_create_with_the_id_of_another_tenants_record_is_refused_and_changes_nothing()
    {
        var id = Guid.NewGuid();
        var slug = $"repeat{Guid.NewGuid():N}"[..16];
        var other = new TenantContext(
            await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Repeat"), slug, "Repeat", true, false);
        await InTenantAsync(other, repo => repo.CreateAsync(new Bolus { Id = id, Timestamp = At, Insulin = 3 }, WriteOrigin.Live));

        var response = await SendAsync(AuthenticatedClient, "bolus", Body("bolus", id));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StoredAsync("bolus")).Should().BeEmpty();
        (await InTenantAsync(other, repo => repo.GetByIdAsync(id)))!.Insulin.Should().Be(3);
    }

    [Fact]
    public async Task A_create_with_the_id_of_a_record_the_history_limit_hides_is_refused_and_changes_nothing()
    {
        var id = Guid.NewGuid();
        var stored = Body("bolus", id);
        stored["timestamp"] = DateTime.UtcNow.AddDays(-3);
        await OkAsync(await SendAsync(AuthenticatedClient, "bolus", stored));
        using var clamped = await CreateHistoryClampedClientAsync();

        var response = await SendAsync(clamped, "bolus", Body("bolus", id, second: true));
        var probe = await SendAsync(clamped, "bolus", Body("bolus", id));

        probe.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StoredAsync("bolus")).Should().ContainSingle().Subject["insulin"]!.GetValue<double>().Should().Be(4);
    }

    [Fact]
    public async Task A_history_limited_member_stores_an_entry_from_before_the_limit_once()
    {
        using var clamped = await CreateHistoryClampedClientAsync();
        var body = Body("bolus", Guid.NewGuid());
        body["timestamp"] = DateTime.UtcNow.AddDays(-3);
        await OkAsync(await SendAsync(clamped, "bolus", body));
        body["isRepeat"] = true;

        (await SendAsync(clamped, "bolus", body)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await StoredAsync("bolus")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_repeat_starts_the_tracker_run_the_first_request_did_not_reach()
    {
        await OkAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v4/trackers/definitions", new
        {
            name = "Site",
            category = "Cannula",
            lifespanHours = 72,
            mode = "Duration",
            triggerEventTypes = new[] { "Site Change" },
        }));
        var id = Guid.NewGuid();
        await StoreUnfinishedAsync("device_events", "event_type, notes", "'SiteChange', 'first'", id);

        for (var i = 0; i < 2; i++)
            await OkAsync(await SendAsync(AuthenticatedClient, "deviceEvent", Body("deviceEvent", id, second: true)));

        var active = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v4/trackers/instances"))!.AsArray();
        active.Should().ContainSingle().Subject!["startedAt"]!.GetValue<DateTime>()
            .Should().BeCloseTo(At, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_repeat_links_the_dose_the_first_request_left_without_its_duplicate_group()
    {
        var id = Guid.NewGuid();
        await StoreUnfinishedAsync("boluses", "insulin, automatic, bolus_kind", "4, false, 'Manual'", id);
        await using var conn = await OpenPostgresAsync();
        Task<long> LinksAsync() =>
            conn.ScalarInTenantAsync<long>("SELECT count(*) FROM linked_records WHERE record_id = @key", id);
        (await LinksAsync()).Should().Be(0);

        await OkAsync(await SendAsync(AuthenticatedClient, "bolus", Body("bolus", id, second: true)));

        (await LinksAsync()).Should().Be(1);
    }

    /// <summary>A row as a request leaves it that stops right after its commit.</summary>
    private async Task StoreUnfinishedAsync(string table, string columns, string values, Guid id)
    {
        await using var conn = await OpenPostgresAsync();
        await using var insert = conn.CreateCommand();
        insert.CommandText = $"""
            INSERT INTO {table} (id, tenant_id, timestamp, sys_created_at, sys_updated_at, {columns})
            VALUES (@id, @tenant, @at, now(), now(), {values})
            """;
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("tenant", Fixture.TenantId);
        insert.Parameters.AddWithValue("at", At);
        await insert.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task A_repeat_that_corrects_the_kind_of_a_change_moves_the_tracker_run()
    {
        foreach (var (name, type) in new[] { ("Cannula", "Site Change"), ("Sensor", "Sensor Change") })
            await OkAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v4/trackers/definitions", new
            {
                name,
                category = name,
                lifespanHours = 72,
                mode = "Duration",
                triggerEventTypes = new[] { type },
            }));
        var id = Guid.NewGuid();
        await OkAsync(await SendAsync(AuthenticatedClient, "deviceEvent", Body("deviceEvent", id)));

        var corrected = Body("deviceEvent", id, second: true);
        corrected["eventType"] = "SensorChange";
        await OkAsync(await SendAsync(AuthenticatedClient, "deviceEvent", corrected));

        var active = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v4/trackers/instances"))!.AsArray();
        active.Should().ContainSingle().Subject!["definitionName"]!.GetValue<string>().Should().Be("Sensor");
    }

    [Fact]
    public async Task A_repeated_reservoir_fill_is_one_reading_and_one_change()
    {
        var id = Guid.NewGuid();
        Task<HttpResponseMessage> ReportAsync(double units, bool repeat, string kind = "Fill") => AuthenticatedClient.PostAsJsonAsync(
            "/api/v4/reservoir/reports", new { recordId = id, isRepeat = repeat, units, kind, timestamp = At });

        await OkAsync(await ReportAsync(85, repeat: false));
        await OkAsync(await ReportAsync(80, repeat: true));

        var snapshots = await OkAsync(await AuthenticatedClient.GetAsync("/api/v4/device-status/pump"));
        snapshots["data"]!.AsArray().Should().ContainSingle().Subject!["reservoir"]!.GetValue<double>().Should().Be(80);
        (await StoredAsync("deviceEvent")).Should().ContainSingle();

        (await ReportAsync(70, repeat: true, kind: "Reading")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await StoredAsync("deviceEvent")).Should().ContainSingle("a correction deletes nothing");
        snapshots = await OkAsync(await AuthenticatedClient.GetAsync("/api/v4/device-status/pump"));
        snapshots["data"]!.AsArray().Should().ContainSingle().Subject!["reservoir"]!.GetValue<double>().Should().Be(80);
    }

    [Fact]
    public async Task A_repeat_with_the_id_of_a_connectors_record_is_refused()
    {
        var id = Guid.NewGuid();
        var first = Body("bolus", id);
        first["dataSource"] = DataSources.GlookoConnector;
        await OkAsync(await SendAsync(AuthenticatedClient, "bolus", first));

        (await SendAsync(AuthenticatedClient, "bolus", Body("bolus", id, second: true)))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_create_with_the_id_of_a_record_an_uploader_holds_by_its_sync_key_is_refused()
    {
        var uploaded = Body("carbs", Guid.NewGuid());
        uploaded.Remove("recordId");
        uploaded["dataSource"] = "aaps";
        uploaded["syncIdentifier"] = "sync-1";
        var id = (await OkAsync(await SendAsync(AuthenticatedClient, "carbs", uploaded)))["id"]!.GetValue<Guid>();

        var response = await SendAsync(AuthenticatedClient, "carbs", Body("carbs", id, second: true));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StoredAsync("carbs")).Should().ContainSingle().Subject["carbs"]!.GetValue<double>().Should().Be(40);
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task An_empty_id_one_beside_a_sync_key_and_one_in_a_bulk_create_are_refused(string kind)
    {
        (await SendAsync(AuthenticatedClient, kind, Body(kind, Guid.Empty))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var keyed = Body(kind, Guid.NewGuid());
        keyed["dataSource"] = "aaps";
        keyed["syncIdentifier"] = "sync-1";
        (await SendAsync(AuthenticatedClient, kind, keyed)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AuthenticatedClient.PostAsJsonAsync($"{Kinds[kind].Route}/bulk", new[] { Body(kind, Guid.NewGuid()) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await StoredAsync(kind)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_repeat_keeps_the_source_of_the_record()
    {
        var id = Guid.NewGuid();
        var first = Body("note", id);
        first["dataSource"] = "diary";
        await OkAsync(await SendAsync(AuthenticatedClient, "note", first));

        await OkAsync(await SendAsync(AuthenticatedClient, "note", Body("note", id, second: true)));

        var stored = (await StoredAsync("note")).Should().ContainSingle().Subject;
        stored["text"]!.GetValue<string>().Should().Be("second");
        stored["dataSource"]!.GetValue<string>().Should().Be("diary");
    }

    [Fact]
    public async Task A_repeat_keeps_the_id_a_v3_edit_stored_the_record_under()
    {
        var id = Guid.NewGuid();
        var served = MongoObjectId.FromGuid(id);
        await OkAsync(await SendAsync(AuthenticatedClient, "bolus", Body("bolus", id)));
        await OkAsync(await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{served}", new { insulin = 4.5 }));
        await using var conn = await OpenPostgresAsync();
        Task<string?> LegacyIdAsync() =>
            conn.ScalarInTenantAsync<string?>("SELECT legacy_id FROM boluses WHERE id = @key", id);
        (await LegacyIdAsync()).Should().Be(served);

        await OkAsync(await SendAsync(AuthenticatedClient, "bolus", Body("bolus", id, second: true)));

        AssertHolds("bolus", (await StoredAsync("bolus")).Should().ContainSingle().Subject, Kinds["bolus"].Second);
        (await LegacyIdAsync()).Should().Be(served);
    }

    [Fact]
    public async Task A_repeat_that_names_a_group_joins_it()
    {
        var bolus = Guid.NewGuid();
        await OkAsync(await SendAsync(AuthenticatedClient, "bolus", Body("bolus", bolus)));
        var carbs = await OkAsync(await SendAsync(AuthenticatedClient, "carbs", Body("carbs", Guid.NewGuid())));
        var group = carbs["correlationId"]!.GetValue<Guid>();

        var again = Body("bolus", bolus, second: true);
        again["correlationId"] = group;
        await OkAsync(await SendAsync(AuthenticatedClient, "bolus", again));

        (await StoredAsync("bolus")).Should().ContainSingle().Subject["correlationId"]!.GetValue<Guid>().Should().Be(group);
    }

    [Fact]
    public async Task A_food_added_again_with_its_id_is_one_food()
    {
        var carbs = Guid.NewGuid();
        await OkAsync(await SendAsync(AuthenticatedClient, "carbs", Body("carbs", carbs)));
        var food = Guid.NewGuid();
        Task<HttpResponseMessage> AddAsync(Guid intake, double amount, bool repeat = false) => AuthenticatedClient.PostAsJsonAsync(
            $"/api/v4/nutrition/carbs/{intake}/foods", new { recordId = food, isRepeat = repeat, carbs = amount, note = "Bread" });

        foreach (var response in await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => AddAsync(carbs, 10))))
            await OkAsync(response);
        await OkAsync(await AddAsync(carbs, 12, repeat: true));
        await OkAsync(await AddAsync(carbs, 10));
        var breakdown = await OkAsync(await AuthenticatedClient.GetAsync($"/api/v4/nutrition/carbs/{carbs}/foods"));

        var line = breakdown["foods"]!.AsArray().Should().ContainSingle().Subject!;
        line["id"]!.GetValue<Guid>().Should().Be(food);
        line["carbs"]!.GetValue<double>().Should().Be(12);

        var elsewhere = Guid.NewGuid();
        await OkAsync(await SendAsync(AuthenticatedClient, "carbs", Body("carbs", elsewhere)));
        (await AddAsync(elsewhere, 14)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    private async Task<T> InTenantAsync<T>(TenantContext tenant, Func<IBolusRepository, Task<T>> action)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        return await action(scope.ServiceProvider.GetRequiredService<IBolusRepository>());
    }
}
