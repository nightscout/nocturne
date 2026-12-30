using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>The site placement and site rotation endpoints, and the <c>site</c> that a record's own request carries.</summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class SitePlacementApiIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Placements = "/api/v4/observations/site-placements";
    private const string Events = "/api/v4/observations/device-events";
    private const string Rotation = "/api/v4/site-rotation";

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, body);
        return body.Length == 0 ? new JsonObject() : JsonNode.Parse(body)!;
    }

    private async Task<string> EventAsync(DateTimeOffset at, string type = "SiteChange", object? site = null)
    {
        var created = await ReadAsync(
            await AuthenticatedClient.PostAsJsonAsync(Events, new { timestamp = at, eventType = type, site }), HttpStatusCode.Created);
        created.AsObject().Select(p => p.Key).Should().NotContain(["site", "inlineSite"], "an older client rejects a field it does not know");
        return (string)created["id"]!;
    }

    private async Task<JsonArray> ListAsync(string query = "") =>
        (await ReadAsync(await AuthenticatedClient.GetAsync(Placements + query)))["data"]!.AsArray();

    private Task<HttpResponseMessage> PostAsync(object body) => AuthenticatedClient.PostAsJsonAsync(Placements, body);

    [Fact]
    public async Task A_site_sent_with_a_device_event_is_listed_and_the_next_change_ends_it()
    {
        var first = await EventAsync(Now.AddDays(-3), site: new { zone = "Front Left Lower Abdomen", arrow = "Up Left" });
        await EventAsync(Now.AddHours(-1), site: new { zone = "Back Right Buttock" });

        var one = (await ListAsync($"?deviceEventId={first}")).Should().ContainSingle().Subject!;
        ((string?)one["bodySite"], (string?)one["arrow"], (string?)one["kind"]).Should().Be(("Front Left Lower Abdomen", "Up Left", "InfusionSite"));
        ((DateTimeOffset)one["removedAt"]!).Should().Be(Now.AddHours(-1));
        (await ListAsync("?zone=Back Right Buttock&kind=InfusionSite")).Should().ContainSingle();
        (await ListAsync("?kind=Sensor")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_site_is_refused_on_a_record_that_can_have_none_and_nothing_is_stored()
    {
        var site = new { zone = "Back Right Buttock" };
        await ReadAsync(await AuthenticatedClient.PostAsJsonAsync(Events, new { timestamp = Now, eventType = "SensorStop", site }), HttpStatusCode.BadRequest);
        await ReadAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", new { timestamp = Now, insulin = 1, automatic = true, site }), HttpStatusCode.BadRequest);
        await ReadAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses/bulk", new object[]
        {
            new { timestamp = Now, insulin = 1, site }, new { timestamp = Now, insulin = 2, kind = "Algorithm", site },
        }), HttpStatusCode.BadRequest);
        await ReadAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/basal-injections",
            new { timestamp = Now, units = 1, site = new { zone = "Back Right Buttock", arrow = "Up" } }), HttpStatusCode.BadRequest);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        ((await db.Boluses.CountAsync()) + (await db.DeviceEvents.CountAsync()) + (await db.BasalInjections.CountAsync()) + (await db.SitePlacements.CountAsync()))
            .Should().Be(0);
    }

    [Fact]
    public async Task An_injection_stores_its_site_and_a_repeat_adds_one_only_when_there_is_none()
    {
        object Injection(object? site) => new { timestamp = Now, units = 10, dataSource = "pen", syncIdentifier = "dose-1", site };
        await ReadAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/basal-injections", Injection(null)), HttpStatusCode.Created);
        (await ListAsync()).Should().BeEmpty();

        await ReadAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/basal-injections", Injection(new { zone = "Side Left Upper Thigh" })));
        await ReadAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/basal-injections", Injection(new { zone = "Back Left Buttock" })));

        var placement = (await ListAsync("?kind=Injection")).Should().ContainSingle().Subject!;
        ((string?)placement["bodySite"]).Should().Be("Side Left Upper Thigh");
        ((DateTimeOffset)placement["removedAt"]!).Should().Be(Now);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bolus_sent_again_keeps_the_site_it_has(bool bulk)
    {
        object Bolus(object? site) => new { timestamp = Now, insulin = 4, dataSource = "app", syncIdentifier = "b-1", site };
        async Task SendAsync(object? site) => await ReadAsync(bulk
            ? await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses/bulk", new[] { Bolus(site) })
            : await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", Bolus(site)), HttpStatusCode.Created);

        await SendAsync(null);
        await SendAsync(new { zone = "Side Left Upper Thigh" });
        await SendAsync(new { zone = "Back Left Buttock" });
        await SendAsync(null);

        ((string?)(await ListAsync()).Should().ContainSingle().Subject!["bodySite"]).Should().Be("Side Left Upper Thigh");
    }

    [Fact]
    public async Task An_edit_of_an_event_changes_its_site_and_leaves_it_when_it_sends_none()
    {
        var id = await EventAsync(Now.AddHours(-2), site: new { zone = "Back Left Buttock", arrow = "Up" });
        await ReadAsync(await AuthenticatedClient.PutAsJsonAsync($"{Events}/{id}", new { timestamp = Now.AddHours(-2), eventType = "SiteChange", site = new { zone = "Back Right Buttock" } }));
        await ReadAsync(await AuthenticatedClient.PutAsJsonAsync($"{Events}/{id}", new { timestamp = Now.AddHours(-1), eventType = "SiteChange" }));

        var placement = (await ListAsync()).Should().ContainSingle().Subject!;
        ((string?)placement["bodySite"], (string?)placement["arrow"]).Should().Be(("Back Right Buttock", null));
        ((DateTimeOffset)placement["timestamp"]!).Should().Be(Now.AddHours(-1), "the site moves in time with its event");
    }

    [Theory]
    [InlineData("Other", "Left Earlobe", "Left Earlobe")]
    [InlineData("BackLeftCalf", null, "Back Left Calf")]
    public async Task An_edit_of_an_event_keeps_the_text_of_a_place_the_map_does_not_have(string stored, string? raw, string served)
    {
        var id = await EventAsync(Now.AddHours(-2), site: new { zone = "Back Left Buttock" });
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.SitePlacements.ExecuteUpdateAsync(s => s.SetProperty(p => p.BodySite, stored).SetProperty(p => p.RawBodySite, raw));

        await ReadAsync(await AuthenticatedClient.PutAsJsonAsync($"{Events}/{id}",
            new { timestamp = Now.AddHours(-2), eventType = "SiteChange", site = new { zone = "Other", arrow = "Up" } }));

        var treatment = (await ReadAsync(await AuthenticatedClient.GetAsync("/api/v1/treatments"))).AsArray().Should().ContainSingle().Subject!;
        ((string?)treatment["location"], (string?)treatment["arrow"]).Should().Be((served, "Up"));
    }

    [Fact]
    public async Task A_site_is_created_changed_and_deleted_and_v1_serves_it()
    {
        var deviceEvent = await EventAsync(Now.AddHours(-2));
        var created = await ReadAsync(await PostAsync(new { kind = "InfusionSite", zone = "Back Left Buttock", deviceEventId = deviceEvent, notes = " sore " }), HttpStatusCode.Created);
        var id = (string)created["id"]!;
        ((string?)created["notes"], (bool)created["placedAtSetByUser"]!).Should().Be(("sore", false));
        await ReadAsync(await PostAsync(new { kind = "InfusionSite", zone = "Back Left Buttock", deviceEventId = deviceEvent }), HttpStatusCode.Conflict);

        var updated = await ReadAsync(await AuthenticatedClient.PutAsJsonAsync($"{Placements}/{id}",
            new { zone = "Back Right Buttock", arrow = "Up", placedAt = Now.AddHours(-2), removedAt = Now.AddHours(-1) }));
        ((bool)updated["placedAtSetByUser"]!, (bool)updated["removedAtSetByUser"]!).Should().Be((false, true), "only a time that changed is the person's");
        var treatment = (await ReadAsync(await AuthenticatedClient.GetAsync("/api/v1/treatments"))).AsArray().Should().ContainSingle().Subject!;
        ((string?)treatment["location"], (string?)treatment["arrow"]).Should().Be(("Back Right Buttock", "Up"));

        await EventAsync(Now.AddMinutes(-10));
        ((DateTimeOffset)(await ReadAsync(await AuthenticatedClient.GetAsync($"{Placements}/{id}")))["removedAt"]!).Should().Be(Now.AddHours(-1));
        var reopened = await ReadAsync(await AuthenticatedClient.PutAsJsonAsync($"{Placements}/{id}", new { zone = "Back Right Buttock", placedAt = Now.AddHours(-3) }));
        ((DateTimeOffset)reopened["removedAt"]!).Should().Be(Now.AddMinutes(-10), "with no end sent the events say when it ended");
        ((bool)reopened["placedAtSetByUser"]!).Should().BeTrue();

        await ReadAsync(await AuthenticatedClient.DeleteAsync($"{Placements}/{id}"), HttpStatusCode.NoContent);
        await ReadAsync(await AuthenticatedClient.GetAsync($"{Placements}/{id}"), HttpStatusCode.NotFound);
        await ReadAsync(await AuthenticatedClient.DeleteAsync($"{Placements}/{id}"), HttpStatusCode.NotFound);
        await ReadAsync(await AuthenticatedClient.PutAsJsonAsync($"{Placements}/{id}", new { zone = "Back Right Buttock" }), HttpStatusCode.NotFound);
        (await ReadAsync(await AuthenticatedClient.GetAsync(Events)))["data"]!.AsArray().Should().HaveCount(2);
    }

    public static TheoryData<object> Refused => new()
    {
        new { zone = "Back Left Buttock", placedAt = Now },
        new { kind = "Sensor", placedAt = Now },
        new { kind = "Sensor", zone = "Back Left Buttock" },
        new { kind = "Sensor", zone = "Back Left Buttock", placedAt = Now.AddHours(1) },
        new { kind = "Sensor", zone = "Back Left Buttock", placedAt = Now, removedAt = Now.AddHours(-1) },
        new { kind = "Injection", zone = "Back Left Buttock", placedAt = Now, arrow = "Up" },
        new { kind = "Sensor", zone = "Back Left Buttock", placedAt = Now, patientDeviceId = Guid.NewGuid() },
        new { kind = "Sensor", zone = "Back Left Buttock", deviceEventId = Guid.NewGuid() },
        new { kind = "Sensor", zone = "Back Left Buttock", deviceEventId = Guid.NewGuid(), bolusId = Guid.NewGuid() },
        new { kind = "Sensor", zone = "Back Left Buttock", placedAt = Now, notes = new string('x', 1001) },
        new { kind = "Sensor", zone = "Back Left Buttock", placedAt = DateTimeOffset.MinValue },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_site_that_is_not_valid_is_refused(object body)
    {
        await ReadAsync(await PostAsync(body), HttpStatusCode.BadRequest);
        (await ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_site_of_another_kind_than_its_event_is_refused()
    {
        var id = await EventAsync(Now);
        await ReadAsync(await PostAsync(new { kind = "Sensor", zone = "Back Left Buttock", deviceEventId = id }), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_v3_erase_of_a_site_change_leaves_no_site()
    {
        await EventAsync(Now.AddHours(-1), site: new { zone = "Back Left Buttock" });
        await SettleHistoryAsync();
        var id = (Guid)(await ListAsync()).Should().ContainSingle().Subject!["id"]!;
        await ReadAsync(await AuthenticatedClient.PutAsJsonAsync(
            $"{Placements}/{id}", new { zone = "Back Left Buttock", notes = "a lump" }));
        var identifier = (string)(await ReadAsync(await AuthenticatedClient.GetAsync("/api/v3/treatments")))["result"]![0]!["identifier"]!;
        (await AuthenticatedClient.DeleteAsync($"/api/v3/treatments/{identifier}?permanent=true")).IsSuccessStatusCode.Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SitePlacements.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        var audit = await db.MutationAuditLog.AsNoTracking().Where(a => a.EntityId == id).ToListAsync();
        audit.Should().Contain(a => a.Action == "update").And.OnlyContain(a => a.ChangesJson == null, "what the erased site was is erased too");
    }

    [Fact]
    public async Task An_upload_that_names_another_zone_gives_back_the_site_it_took_over()
    {
        await ReadAsync(await PostAsync(new { kind = "InfusionSite", zone = "Back Left Buttock", placedAt = Now.AddHours(-30) }), HttpStatusCode.Created);
        var post = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { eventType = "Site Change", created_at = Now.AddHours(-1), enteredBy = "openaps://AAPS", location = "Front Left Lower Abdomen", arrow = "Up" },
        });
        post.IsSuccessStatusCode.Should().BeTrue(await post.Content.ReadAsStringAsync());

        var stored = await ListAsync("?sort=timestamp_asc");
        stored.Select(p => (string?)p!["bodySite"]).Should().Equal("Back Left Buttock", "Front Left Lower Abdomen");
        ((DateTimeOffset)stored[0]!["removedAt"]!).Should().Be(Now.AddHours(-1));
        stored[0]!["deviceEventId"].Should().BeNull();
    }

    [Theory]
    [InlineData("{\"location\":\"<none>\"}")]
    [InlineData("{\"arrow\":\"Up\"}")]
    [InlineData("{\"location\":\"<none>\",\"arrow\":\"<none>\"}")]
    public async Task An_upload_that_names_no_zone_leaves_the_site_its_event_took_over(string sent)
    {
        var site = await ReadAsync(
            await PostAsync(new { kind = "InfusionSite", zone = "Back Left Buttock", arrow = "Left", placedAt = Now.AddHours(-2), notes = "sore" }), HttpStatusCode.Created);
        var upload = JsonNode.Parse(sent)!.AsObject();
        upload["eventType"] = "Site Change";
        upload["created_at"] = Now.AddHours(-1).ToString("O");
        await ReadAsync(await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(upload)));

        var stored = (await ListAsync()).Should().ContainSingle().Subject!;
        ((string?)stored["id"], (string?)stored["bodySite"], (string?)stored["arrow"], (string?)stored["notes"])
            .Should().Be(((string?)site["id"], "Back Left Buttock", "Left", "sore"));
        stored["deviceEventId"].Should().NotBeNull();
    }

    [Fact]
    public async Task The_same_change_from_a_second_source_does_not_end_its_site()
    {
        async Task<string> FromAsync(string source, DateTimeOffset at, object? site) => (string)(await ReadAsync(
            await AuthenticatedClient.PostAsJsonAsync(Events, new { timestamp = at, eventType = "SiteChange", dataSource = source, site }), HttpStatusCode.Created))["id"]!;
        await FromAsync("one", Now.AddHours(-5), new { zone = "Back Left Buttock" });
        var copy = await FromAsync("two", Now.AddHours(-5).AddMinutes(1), null);

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.DeviceEvents.CountAsync(e => e.IsDuplicate)).Should().Be(1, copy);
        (await ListAsync()).Should().ContainSingle().Which!["removedAt"].Should().BeNull();
    }

    [Fact]
    public async Task A_site_recorded_after_its_change_is_told_as_that_treatment()
    {
        var change = await EventAsync(Now.AddMinutes(-30));
        await ReadAsync(await PostAsync(new { kind = "InfusionSite", zone = "Back Left Buttock", placedAt = Now.AddMinutes(-20) }), HttpStatusCode.Created);

        (await ListAsync($"?deviceEventId={change}")).Should().ContainSingle();
        var served = (await ReadAsync(await AuthenticatedClient.GetAsync("/api/v1/treatments?count=10"))).AsArray();
        served.Should().ContainSingle().Which!["location"]!.GetValue<string>().Should().Be("Back Left Buttock");
    }

    [Fact]
    public async Task A_writer_of_recent_history_is_not_told_of_changes_before_it()
    {
        await EventAsync(Now.AddDays(-20));
        var clamped = await CreateHistoryClampedClientAsync();
        var created = await ReadAsync(
            await clamped.PostAsJsonAsync(Placements, new { kind = "InfusionSite", zone = "Back Left Buttock", placedAt = Now.AddDays(-25) }), HttpStatusCode.Created);

        (created["removedAt"], created["closedByDeviceEventId"], created["deviceEventId"]).Should().Be((null, null, null));
        ((DateTimeOffset)(await ListAsync()).Should().ContainSingle().Subject!["removedAt"]!).Should().Be(Now.AddDays(-20));
    }

    [Fact]
    public async Task A_share_that_may_read_all_it_can_be_given_is_refused_the_sites()
    {
        await EventAsync(Now.AddHours(-1), site: new { zone = "Back Left Buttock" });
        using var owner = AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var link = await ReadAsync(await owner.PostAsync("/api/v4/share/rotate", null));
        (await owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes = Scope.PublicShareScopes })).EnsureSuccessStatusCode();
        ((MemoryCache)Fixture.Services.GetRequiredService<IMemoryCache>()).Clear();
        using var share = Fixture.CreateApexClient();
        share.DefaultRequestHeaders.Host = new Uri((string)link["url"]!).Authority;
        (await share.GetAsync("/api/v4/glucose/sensor")).StatusCode.Should().Be(HttpStatusCode.OK, "the share itself works");

        foreach (var path in new[] { Placements, $"{Placements}?kind=Injection", $"{Rotation}/zones?kind=Sensor", $"{Rotation}/zones?kind=Injection", $"{Rotation}/runs-without-site", $"{Rotation}/settings" })
            (await share.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
    }

    [Fact]
    public async Task Settings_are_off_at_first_and_a_change_of_one_kind_keeps_the_others()
    {
        var before = (await ReadAsync(await AuthenticatedClient.GetAsync($"{Rotation}/settings")))["kinds"]!.AsArray();
        before.Select(k => (bool)k!["enabled"]!).Should().Equal(false, false, false);

        await ReadAsync(await AuthenticatedClient.PutAsJsonAsync($"{Rotation}/settings", new { kinds = new[] { new { kind = "Sensor", enabled = true, restDays = 7 } } }));
        var after = (await ReadAsync(await AuthenticatedClient.GetAsync($"{Rotation}/settings")))["kinds"]!.AsArray();
        after.Select(k => ((string?)k!["kind"], (bool)k["enabled"]!, (int)k["restDays"]!)).Should().Equal(
            ("InfusionSite", false, 14), ("Sensor", true, 7), ("Injection", false, 28));

        foreach (var days in new[] { -1, 366 })
            await ReadAsync(await AuthenticatedClient.PutAsJsonAsync($"{Rotation}/settings", new { kinds = new[] { new { kind = "Sensor", enabled = true, restDays = days } } }), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_zones_say_what_rests_and_a_reader_of_recent_history_gets_only_what_is_worn()
    {
        await EventAsync(Now.AddDays(-20), site: new { zone = "Back Left Buttock" });
        await EventAsync(Now.AddDays(-17), site: new { zone = "Back Right Buttock" });
        await EventAsync(Now.AddDays(-3), site: new { zone = "Front Left Lower Abdomen" });

        var map = await ReadAsync(await AuthenticatedClient.GetAsync($"{Rotation}/zones?kind=InfusionSite"));
        string? StateOf(JsonNode state, string zone) => (string?)state["zones"]!.AsArray().Single(z => (string?)z!["zone"] == zone)!["state"];
        (StateOf(map, "Back Left Buttock"), StateOf(map, "Back Right Buttock"), StateOf(map, "Front Left Lower Abdomen"), StateOf(map, "Side Left Upper Arm"))
            .Should().Be(("Rested", "Resting", "InUse", "NotUsed"));
        ((string?)map["suggestedZone"], (bool)map["suggestedIsResting"]!).Should().Be(("Back Left Buttock", false));

        var clamped = await CreateHistoryClampedClientAsync();
        var limited = await ReadAsync(await clamped.GetAsync($"{Rotation}/zones?kind=InfusionSite"));
        ((bool)limited["historyLimited"]!, (string?)limited["suggestedZone"]).Should().Be((true, null));
        (StateOf(limited, "Front Left Lower Abdomen"), StateOf(limited, "Back Left Buttock")).Should().Be(("InUse", null));
        var listed = (await ReadAsync(await clamped.GetAsync(Placements)))["data"]!.AsArray().Should().ContainSingle().Subject!;
        ((string?)listed["bodySite"], listed["dataSource"]).Should().Be(("Front Left Lower Abdomen", null));
    }

    [Fact]
    public async Task A_running_tracker_needs_a_site_until_one_is_recorded_and_only_when_its_kind_is_on()
    {
        var deviceEvent = await EventAsync(Now.AddDays(-1));
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var definition = new TrackerDefinitionEntity { Id = Guid.CreateVersion7(), Name = "Site", Category = TrackerCategory.Cannula, CreatedBy = "t" };
            db.TrackerDefinitions.Add(definition);
            db.TrackerInstances.Add(new TrackerInstanceEntity { Id = Guid.CreateVersion7(), DefinitionId = definition.Id, StartedAt = Now.AddDays(-1).UtcDateTime, StartTreatmentId = deviceEvent, CreatedBy = "t" });
            await db.SaveChangesAsync();
        }

        async Task<JsonArray> NeededAsync() => (await ReadAsync(await AuthenticatedClient.GetAsync($"{Rotation}/runs-without-site"))).AsArray();
        (await NeededAsync()).Should().BeEmpty("the kind is off");
        await ReadAsync(await AuthenticatedClient.PutAsJsonAsync($"{Rotation}/settings", new { kinds = new[] { new { kind = "InfusionSite", enabled = true, restDays = 14 } } }));

        var needed = (await NeededAsync()).Should().ContainSingle().Subject!;
        ((string?)needed["kind"]).Should().Be("InfusionSite");
        var run = (string?)needed["trackerInstanceId"];
        using (var devices = await ScopedAsync(Scope.DevicesReadWrite))
        {
            (await ReadAsync(await devices.GetAsync($"{Rotation}/runs-without-site"))).AsArray().Should().BeEmpty("it reads no trackers");
            await ReadAsync(
                await devices.PostAsJsonAsync(Placements, new { kind = "InfusionSite", zone = "Back Left Buttock", trackerInstanceId = run }), HttpStatusCode.BadRequest);
        }

        await ReadAsync(await PostAsync(new { kind = "Sensor", zone = "Back Left Buttock", trackerInstanceId = run }), HttpStatusCode.BadRequest);
        var created = await ReadAsync(await PostAsync(new { kind = "InfusionSite", zone = "Back Left Buttock", trackerInstanceId = run }), HttpStatusCode.Created);
        ((string?)created["deviceEventId"], (string?)created["trackerInstanceId"], (DateTimeOffset)created["timestamp"]!, (bool)created["placedAtSetByUser"]!)
            .Should().Be((deviceEvent, run, Now.AddDays(-1), false), "the site belongs to the event the run started with");
        (await NeededAsync()).Should().BeEmpty();
    }

    private async Task<HttpClient> ScopedAsync(params string[] scopes)
    {
        using var owner = AuthTestHelpers.CreateAuthenticatedSubjectClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var grant = await ReadAsync(
            await owner.PostAsJsonAsync("/api/auth/direct-grants", new { label = "site-scope", scopes }));
        return AuthTestHelpers.CreateBearerClient(Fixture, (string)grant["token"]!);
    }

    [Theory]
    [InlineData("/api/v4/insulin/boluses", false)]
    [InlineData("/api/v4/insulin/boluses/bulk", true)]
    [InlineData("/api/v4/insulin/basal-injections", false)]
    [InlineData("/api/v4/insulin/basal-injections/bulk", true)]
    public async Task A_dose_with_a_site_needs_the_scope_that_sites_are_written_under(string path, bool bulk)
    {
        object Dose(string key, object? site) => path.Contains("boluses", StringComparison.Ordinal)
            ? new { timestamp = Now, insulin = 4, dataSource = "app", syncIdentifier = key, site }
            : new { timestamp = Now, units = 4, dataSource = "app", syncIdentifier = key, site };
        Task<HttpResponseMessage> SendAsync(HttpClient client, string key, object? site) => bulk
            ? client.PostAsJsonAsync(path, new[] { Dose(key, site) })
            : client.PostAsJsonAsync(path, Dose(key, site));
        var site = new { zone = "Side Left Upper Thigh" };
        using var doses = await ScopedAsync(Scope.TreatmentsReadWrite, Scope.DevicesRead);
        using var both = await ScopedAsync(Scope.TreatmentsReadWrite, Scope.DevicesReadWrite);

        await ReadAsync(await SendAsync(doses, "one", null), HttpStatusCode.Created);
        await ReadAsync(await SendAsync(doses, "two", site), HttpStatusCode.Forbidden);
        (await ListAsync()).Should().BeEmpty();
        await ReadAsync(await SendAsync(both, "three", site), HttpStatusCode.Created);
        (await ListAsync()).Should().ContainSingle();
    }

    private async Task<HttpClient> MemberAsync(params string[] permissions)
    {
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Site Member", permissions);
        return AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
    }

    public static TheoryData<bool, bool> InjectionReaders => new()
    {
        { false, false },
        { false, true },
        { true, false },
        { true, true },
    };

    [Theory]
    [MemberData(nameof(InjectionReaders))]
    public async Task The_site_of_an_injection_is_told_only_to_a_reader_of_treatments(bool isMember, bool readsTreatments)
    {
        await EventAsync(Now.AddHours(-1), site: new { zone = "Back Left Buttock" });
        var dose = (string)(await ReadAsync(
            await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", new { timestamp = Now.AddHours(-2), insulin = 4 }), HttpStatusCode.Created))["id"]!;
        await ReadAsync(await PostAsync(new { kind = "Injection", zone = "Side Left Upper Thigh", bolusId = dose }), HttpStatusCode.Created);
        var id = (string)(await ListAsync("?kind=Injection")).Single()!["id"]!;
        string[] scopes = readsTreatments ? [Scope.DevicesReadWrite, Scope.TreatmentsRead] : [Scope.DevicesReadWrite];
        using var reader = isMember ? await MemberAsync(scopes) : await ScopedAsync(scopes);
        var (found, about) = readsTreatments ? (HttpStatusCode.OK, HttpStatusCode.OK) : (HttpStatusCode.NotFound, HttpStatusCode.Forbidden);

        var page = await ReadAsync(await reader.GetAsync(Placements));
        page["data"]!.AsArray().Select(p => (string?)p!["kind"])
            .Should().Equal(readsTreatments ? ["InfusionSite", "Injection"] : ["InfusionSite"]);
        ((int)page["pagination"]!["total"]!).Should().Be(readsTreatments ? 2 : 1);
        var inZone = await ReadAsync(await reader.GetAsync($"{Placements}?zone=Side Left Upper Thigh"));
        ((int)inZone["pagination"]!["total"]!).Should().Be(readsTreatments ? 1 : 0);

        (await reader.GetAsync($"{Placements}/{id}")).StatusCode.Should().Be(found);
        if (!readsTreatments)
        {
            async Task<string> AnswerAsync(HttpMethod method, string path, string value)
            {
                using var request = new HttpRequestMessage(method, path + value);
                if (method == HttpMethod.Put)
                    request.Content = JsonContent.Create(new { zone = "Back Left Buttock" });
                using var response = await reader.SendAsync(request);
                var body = (await response.Content.ReadAsStringAsync()).Replace(value, "the id", StringComparison.Ordinal);
                var told = body.Length == 0 ? new JsonObject() : JsonNode.Parse(body)!.AsObject();
                told.Remove("traceId");
                return $"{response.StatusCode} {told.ToJsonString()}";
            }

            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Put, HttpMethod.Delete })
                (await AnswerAsync(method, $"{Placements}/", id)).Should().Be(await AnswerAsync(method, $"{Placements}/", $"{Guid.NewGuid()}"));
            (await AnswerAsync(HttpMethod.Get, $"{Placements}?bolusId=", dose))
                .Should().Be(await AnswerAsync(HttpMethod.Get, $"{Placements}?bolusId=", $"{Guid.NewGuid()}"));
        }

        foreach (var query in new[] { "?kind=Injection", $"?bolusId={dose}", $"?basalInjectionId={Guid.NewGuid()}" })
            (await reader.GetAsync(Placements + query)).StatusCode.Should().Be(about, query);
        (await reader.GetAsync($"{Rotation}/zones?kind=Injection")).StatusCode.Should().Be(about);
        var map = await ReadAsync(await reader.GetAsync($"{Rotation}/zones?kind=InfusionSite"));
        map.ToJsonString().Should().NotContain("Injection");
        (await reader.PutAsJsonAsync($"{Placements}/{id}", new { zone = "Back Left Buttock" })).StatusCode.Should().Be(found);
        (await reader.PostAsJsonAsync(Placements, new { kind = "Injection", zone = "Back Left Buttock", placedAt = Now })).StatusCode
            .Should().Be(readsTreatments ? HttpStatusCode.Created : HttpStatusCode.Forbidden);
        (await reader.DeleteAsync($"{Placements}/{id}")).StatusCode.Should().Be(readsTreatments ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
        ((string?)(await ListAsync("?kind=Injection")).FirstOrDefault(p => (string?)p!["id"] == id)?["bodySite"])
            .Should().Be(readsTreatments ? null : "Side Left Upper Thigh", "a caller who is not told of it does not change it");
    }

    [Fact]
    public async Task A_site_names_a_dose_only_for_a_caller_that_reads_doses()
    {
        var bolus = (string)(await ReadAsync(
            await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", new { timestamp = Now.AddHours(-1), insulin = 4 }), HttpStatusCode.Created))["id"]!;
        var body = new { kind = "Injection", zone = "Side Left Upper Thigh", bolusId = bolus };
        using var devices = await ScopedAsync(Scope.DevicesReadWrite);
        using var both = await ScopedAsync(Scope.DevicesReadWrite, Scope.TreatmentsRead);

        await ReadAsync(await devices.PostAsJsonAsync(Placements, body), HttpStatusCode.Forbidden);
        await ReadAsync(await both.PostAsJsonAsync(Placements, body), HttpStatusCode.Created);
    }
}
