using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Monitoring;

/// <summary>
/// The answer to a phone that follows (<c>GET /api/v4/follow</c>) on real Postgres with row level security: what
/// each built-in role is told, that it agrees with the endpoint of each part, and that nothing of another tenant
/// is in it.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class FollowIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Follow = "/api/v4/follow";
    private const string Trusted = "/api/v4/glucose/sensor/trusted";
    private const string Rules = "/api/v4/alert-rules";
    private const string Windows = "/api/v4/alerts/dnd/windows";
    private const string Profile = "/api/v4/profile";
    private const string PatientRecord = "/api/v4/patient-record";
    private const string BodyWeight = "/api/v4/body-weight";
    private const string Registration = "/api/v4/profile/remote-control";
    private const string Trackers = "/api/v4/trackers/definitions";
    private const string Settings = "/api/v3/settings";
    private const string PhoneToken = "invented-push-token";

    /// <summary>What AAPS keeps for paired phones: its settings, a pairing key, the last bolus command and its answer.</summary>
    private static readonly (string Identifier, string Content)[] AapsDocuments =
    [
        ("aaps", "invented settings"),
        ("aaps_clientcontrol_key_phone", "invented pairing key"),
        ("aaps_clientcontrol_ack_phone", "invented answer"),
        ("aaps_clientcontrol_wizard_phone", "bolus of 2.5 U"),
    ];

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private HttpClient _owner = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _owner = await MemberAsync("Follow Owner", [Scope.FullAccess]);
    }

    public override async Task DisposeAsync()
    {
        _owner.Dispose();
        await base.DisposeAsync();
    }

    public static TheoryData<string, string, string, string> StatusesByRole => new()
    {
        { RoleSeeds.Owner, "read", "read", "read" },
        { RoleSeeds.Admin, "read", "read", "read" },
        { RoleSeeds.Caretaker, "read", "read", "read" },
        { RoleSeeds.Clinician, "read", "read", "read" },
        { RoleSeeds.Follower, "read", "read", "read" },
        { RoleSeeds.Viewer, "read", "not_permitted", "not_permitted" },
    };

    [Theory]
    [MemberData(nameof(StatusesByRole))]
    public async Task Each_role_reads_only_the_parts_its_permissions_give(
        string role, string readings, string alerts, string checkIn)
    {
        await StoreReadingsAsync(_owner, (100, 10));
        await StoreCheckInAsync(_owner, minutesAgo: 5, battery: 64);
        await OpenAlertAsync(Fixture.TenantId);
        using var member = await MemberAsync($"Follow {role}", RoleSeeds.Permissions[role]);

        var answer = await FollowAsync(member);

        Status(answer, "readings").Should().Be(readings);
        Status(answer, "openAlerts").Should().Be(alerts);
        Status(answer, "alertRules").Should().Be(alerts);
        Status(answer, "dndWindows").Should().Be(alerts);
        Status(answer, "checkIn").Should().Be(checkIn);
        answer["readings"]!["items"]!.AsArray().Should().ContainSingle();
        if (alerts == "read")
        {
            answer["openAlerts"]!["items"]!.AsArray().Should().ContainSingle();
            answer["checkIn"]!["latest"]!["batteryPercent"]!.GetValue<int>().Should().Be(64);
        }
        else
        {
            answer["openAlerts"]!["items"].Should().BeNull("a part that was not read is never an empty list");
            answer["alertRules"]!["version"].Should().BeNull();
            answer["dndWindows"]!["version"].Should().BeNull();
            answer["checkIn"]!["latest"].Should().BeNull();
        }
    }

    [Fact]
    public async Task A_member_with_no_permission_is_refused()
    {
        using var denied = await MemberAsync("Follow Denied", RoleSeeds.Permissions[RoleSeeds.Denied]);

        (await denied.GetAsync(Follow)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_follower_reads_the_rules_and_windows_and_changes_nothing()
    {
        var excursion = await OpenAlertAsync(Fixture.TenantId);
        using var follower = await MemberAsync("Follow Follower", RoleSeeds.Permissions[RoleSeeds.Follower]);

        (await follower.GetAsync(Rules)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await follower.GetAsync($"{Windows}/active")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await follower.PostAsJsonAsync(Windows, new { id = Guid.NewGuid(), scope = "all", startedAt = Now }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await follower.PatchAsync($"{Rules}/{Guid.NewGuid()}/toggle", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await follower.PostAsJsonAsync("/api/v4/glucose/sensor", new { timestamp = Now, mgdl = 100 }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var acknowledged = await follower.PostAsJsonAsync($"/api/v4/alerts/excursions/{excursion}/acknowledge", new { });
        acknowledged.StatusCode.Should().Be(HttpStatusCode.OK, await acknowledged.Content.ReadAsStringAsync());

        var own = (await FollowAsync(follower))["openAlerts"]!["items"]!.AsArray().Single()!;
        own["mutedByCaller"]!.GetValue<bool>().Should().BeTrue();
        own["acknowledgesForEveryone"]!.GetValue<bool>().Should().BeFalse();
        var others = (await FollowAsync(_owner))["openAlerts"]!["items"]!.AsArray().Single()!;
        others["mutedByCaller"]!.GetValue<bool>().Should().BeFalse("a follower mutes for themselves only");
        others["acknowledgedAt"].Should().BeNull();
    }

    /// <summary>What <c>role-summary.svelte.ts</c> tells the person who gives the role, read as a phone reads it.</summary>
    [Fact]
    public async Task A_follower_reads_what_the_words_of_the_role_say_and_a_viewer_does_not()
    {
        await StoreTherapyAsync();
        using var follower = await MemberAsync("Therapy Follower", RoleSeeds.Permissions[RoleSeeds.Follower]);
        using var viewer = await MemberAsync("Therapy Viewer", RoleSeeds.Permissions[RoleSeeds.Viewer]);

        var record = await JsonAsync(follower, PatientRecord);
        record["preferredName"]!.GetValue<string>().Should().Be("Sam");
        record["dateOfBirth"]!.GetValue<string>().Should().Be("2015-04-03");
        record["diagnosisDate"]!.GetValue<string>().Should().Be("2019-10-11");
        (await JsonAsync(follower, BodyWeight)).ToJsonString().Should().Contain("31.5");
        var registration = (await JsonAsync(follower, $"{Registration}/trio")).AsObject();
        registration["remoteCommands"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Equal("bolus");
        registration.ToJsonString().Should().NotContain(PhoneToken, "the words do not name the push token");
        foreach (var url in new[] { $"{Profile}/settings", "/api/v1/profile", "/api/v4/timezone-timeline", "/api/v4/observations/notes" })
            (await follower.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, url);
        (await JsonAsync(follower, Trackers)).AsArray().Single()!["name"]!.GetValue<string>().Should().Be("Sensor");
        (await JsonAsync(viewer, Trackers)).AsArray().Should().BeEmpty();
        foreach (var (identifier, content) in AapsDocuments)
            (await JsonAsync(follower, $"{Settings}/{identifier}")).ToJsonString().Should().Contain(content, identifier);

        string[] therapy =
        [
            PatientRecord, BodyWeight, $"{Registration}/trio", $"{Profile}/settings", "/api/v1/profile",
            "/api/v4/timezone-timeline", .. AapsDocuments.Select(d => $"{Settings}/{d.Identifier}"),
        ];
        foreach (var url in therapy)
            (await viewer.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Forbidden, url);
    }

    [Fact]
    public async Task A_follower_is_refused_every_write_of_therapy_and_the_list_the_search_and_the_history_of_settings()
    {
        await StoreTherapyAsync();
        using var follower = await MemberAsync("Refused Follower", RoleSeeds.Permissions[RoleSeeds.Follower]);
        var command = $"{Settings}/{AapsDocuments[^1].Identifier}";
        var document = new { date = Now.ToUnixTimeMilliseconds(), app = "AAPS", envelope = "changed" };

        HttpResponseMessage[] refused =
        [
            await follower.GetAsync(Settings),
            await follower.GetAsync($"{Settings}?identifier$re=aaps"),
            await follower.GetAsync($"{Settings}/history"),
            await follower.GetAsync($"{Settings}/history/0"),
            await follower.PostAsJsonAsync(Settings, document),
            await follower.PutAsJsonAsync(command, document),
            await follower.PatchAsJsonAsync(command, document),
            await follower.DeleteAsync(command),
            await follower.PutAsJsonAsync(PatientRecord, new { preferredName = "Changed" }),
            await follower.PostAsJsonAsync(BodyWeight, new { mills = Now.ToUnixTimeMilliseconds(), weightKg = 40 }),
            await follower.DeleteAsync($"{Profile}/by-name/Default"),
            await follower.PostAsJsonAsync("/api/v1/profile", new { defaultProfile = "Default" }),
            await follower.PutAsJsonAsync($"{Registration}/trio", new { deviceToken = "", bundleIdentifier = "", isAPNSProduction = true }),
            await follower.DeleteAsync($"{Registration}/trio"),
        ];

        refused.Should().AllSatisfy(answer => answer.StatusCode.Should().Be(
            HttpStatusCode.Forbidden, $"{answer.RequestMessage!.Method} {answer.RequestMessage.RequestUri!.PathAndQuery}"));
        (await JsonAsync(_owner, command)).ToJsonString().Should().Contain(AapsDocuments[^1].Content);
        (await JsonAsync(_owner, PatientRecord))["preferredName"]!.GetValue<string>().Should().Be("Sam");
    }

    [Fact]
    public async Task The_readings_and_alerts_are_those_of_their_own_endpoints()
    {
        await StoreReadingsAsync(_owner, (100, 40), (90, 20), (80, 10));
        await StoreReadingAsync(_owner, 61, minutesAgo: 5, quality: "invalid");
        await StoreReadingAsync(_owner, 101, minutesAgo: 40, source: "second-uploader");
        await OpenAlertAsync(Fixture.TenantId);
        var since = Uri.EscapeDataString(Now.AddMinutes(-30).ToString("O"));

        var answer = await FollowAsync(_owner, $"?since={since}");

        var trusted = await JsonAsync(_owner, $"{Trusted}?from={since}");
        var readings = answer["readings"]!["items"]!.AsArray();
        readings.ToJsonString().Should().Be(trusted["data"]!.AsArray().ToJsonString());
        readings.Select(r => r!["mgdl"]!.GetValue<double>()).Should().Equal([80, 90]);
        readings.Should().OnlyContain(r => r!["createdAt"]!.GetValue<DateTime>() > Now.UtcDateTime.AddMinutes(-5));
        answer["readings"]!["truncated"]!.GetValue<bool>().Should().BeFalse();

        var active = await JsonAsync(_owner, "/api/v4/alerts/active");
        answer["openAlerts"]!["items"]!.ToJsonString().Should().Be(active.ToJsonString());
    }

    [Fact]
    public async Task A_reading_two_sources_uploaded_is_served_as_the_list_serves_it()
    {
        await StoreReadingAsync(_owner, 100, minutesAgo: 10, source: "first-uploader");
        await StoreReadingAsync(_owner, 100, minutesAgo: 10, source: "second-uploader");

        var answer = await FollowAsync(_owner);

        var trusted = await JsonAsync(_owner, Trusted);
        answer["readings"]!["items"]!.ToJsonString().Should().Be(trusted["data"]!.ToJsonString());
        answer["readings"]!["items"]!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task Nothing_of_another_tenant_is_in_the_answer()
    {
        var slug = $"follow-{Guid.NewGuid():N}"[..20];
        var other = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Other");
        await using (var conn = await OpenPostgresAsync())
        {
            var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, other, "Other Owner");
            using var otherOwner = AuthTestHelpers.CreateTenantBearerClient(
                Fixture, slug, AuthTestHelpers.GetBaseDomain(ApiClient), token);
            await StoreReadingsAsync(otherOwner, (55, 10));
            await StoreCheckInAsync(otherOwner, minutesAgo: 1, battery: 12);
            await OpenAlertAsync(other);

            (await FollowAsync(otherOwner))["readings"]!["items"]!.AsArray().Should().ContainSingle("the seed is there to be leaked");
        }

        var before = await FollowAsync(_owner);

        before["readings"]!["items"]!.AsArray().Should().BeEmpty();
        before["openAlerts"]!["items"]!.AsArray().Should().BeEmpty();
        before["checkIn"]!["latest"].Should().BeNull();
        Status(before, "checkIn").Should().Be("read");
    }

    [Fact]
    public async Task The_versions_change_only_when_a_rule_or_a_window_does()
    {
        await OpenAlertAsync(Fixture.TenantId);
        var first = await FollowAsync(_owner);
        await StoreReadingsAsync(_owner, (100, 10));
        var second = await FollowAsync(_owner);
        Version(second, "alertRules").Should().Be(Version(first, "alertRules"));
        Version(second, "dndWindows").Should().Be(Version(first, "dndWindows"));

        var rule = (await JsonAsync(_owner, Rules)).AsArray().Single()!["id"]!.GetValue<string>();
        (await _owner.PatchAsync($"{Rules}/{rule}/toggle", null)).EnsureSuccessStatusCode();
        var toggled = await FollowAsync(_owner);
        Version(toggled, "alertRules").Should().NotBe(Version(first, "alertRules"));
        Version(toggled, "dndWindows").Should().Be(Version(first, "dndWindows"));

        var window = Guid.NewGuid();
        (await _owner.PostAsJsonAsync(Windows, new { id = window, scope = "lows", startedAt = Now })).EnsureSuccessStatusCode();
        var muted = await FollowAsync(_owner);
        Version(muted, "dndWindows").Should().NotBe(Version(first, "dndWindows"));
        Version(muted, "alertRules").Should().Be(Version(toggled, "alertRules"));

        (await _owner.PostAsync($"{Windows}/{window}/clear", null)).EnsureSuccessStatusCode();
        Version(await FollowAsync(_owner), "dndWindows").Should().Be(Version(first, "dndWindows"));
    }

    [Fact]
    public async Task The_check_in_is_the_newest_of_a_phone_and_not_of_a_transmitter_or_a_wrong_clock()
    {
        await StoreCheckInAsync(_owner, minutesAgo: 30, battery: 20);
        await StoreCheckInAsync(_owner, minutesAgo: 12, battery: 71);
        await StoreCheckInAsync(_owner, minutesAgo: 3, battery: null, type: "DEXCOM_TRANSMITTER");
        await StoreCheckInAsync(_owner, minutesAgo: -60, battery: 99);

        var latest = (await FollowAsync(_owner))["checkIn"]!["latest"]!;

        latest["batteryPercent"]!.GetValue<int>().Should().Be(71);
        latest["app"]!.GetValue<string>().Should().Be("client-app");
        latest["time"]!.GetValue<DateTime>().Should().BeCloseTo(Now.UtcDateTime.AddMinutes(-12), TimeSpan.FromSeconds(1));
        latest["receivedAt"]!.GetValue<DateTime>().Should().BeAfter(Now.UtcDateTime.AddMinutes(-5));
    }

    [Fact]
    public async Task A_reading_dated_ahead_is_named_and_not_listed()
    {
        await StoreReadingAsync(_owner, 100, minutesAgo: -90);

        var readings = (await FollowAsync(_owner))["readings"]!;

        readings["items"]!.AsArray().Should().BeEmpty();
        readings["datedAhead"]!.GetValue<DateTime>().Should().BeCloseTo(Now.UtcDateTime.AddMinutes(90), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_member_limited_to_the_last_24_hours_is_told_what_is_open_and_no_older_check_in()
    {
        await StoreCheckInAsync(_owner, minutesAgo: 60 * 30, battery: 40);
        await StoreReadingsAsync(_owner, (100, 60 * 30), (90, 60));
        await OpenAlertAsync(Fixture.TenantId, daysAgo: 3);
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedHistoryClampedSubjectAsync(conn, Fixture.TenantId, "Follow Limited");
        using var limited = AuthTestHelpers.CreateBearerClient(Fixture, token);

        var answer = await FollowAsync(limited, $"?since={Uri.EscapeDataString(Now.AddDays(-2).ToString("O"))}");

        answer["openAlerts"]!["items"]!.AsArray().Should().ContainSingle();
        answer["readings"]!["items"]!.AsArray().Should().ContainSingle();
        answer["readings"]!["truncated"]!.GetValue<bool>().Should().BeTrue();
        answer["checkIn"]!["latest"].Should().BeNull();
        (await FollowAsync(_owner))["checkIn"]!["latest"]!["batteryPercent"]!.GetValue<int>().Should().Be(40);
    }

    [Fact]
    public async Task A_guest_link_and_a_caller_with_no_credential_are_refused()
    {
        await using var conn = await OpenPostgresAsync();
        var (adminId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Follow Admin");
        using var admin = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, adminId));
        using var link = await admin.PostAsJsonAsync("/api/v4/guest-links", new
        {
            label = "Visitor",
            scopes = new[] { "glucose.read", "alerts.read" },
        });
        link.StatusCode.Should().Be(HttpStatusCode.OK, await link.Content.ReadAsStringAsync());
        var code = (await link.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>();
        using var guest = Fixture.CreateHttpClient(new HttpClientHandler { UseCookies = true });
        (await guest.PostAsJsonAsync("/api/v4/guest-links/activate", new { code })).EnsureSuccessStatusCode();
        using var nobody = Fixture.CreateHttpClient("nocturne-api", "http");

        (await guest.GetAsync(Follow)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await nobody.GetAsync(Follow)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static string Status(JsonNode answer, string part) => answer[part]!["status"]!.GetValue<string>();

    private static string Version(JsonNode answer, string part) => answer[part]!["version"]!.GetValue<string>();

    private static Task<JsonNode> FollowAsync(HttpClient client, string query = "") => JsonAsync(client, Follow + query);

    private static async Task<JsonNode> JsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!;
    }

    private async Task<HttpClient> MemberAsync(string name, IReadOnlyCollection<string> permissions)
    {
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, name, [.. permissions]);
        return AuthTestHelpers.CreateBearerClient(Fixture, token);
    }

    private async Task StoreTherapyAsync()
    {
        foreach (var (identifier, content) in AapsDocuments)
        {
            await StoredAsync(_owner.PutAsJsonAsync(
                $"{Settings}/{identifier}", new { date = Now.ToUnixTimeMilliseconds(), app = "AAPS", envelope = content }));
        }

        await StoredAsync(_owner.PostAsJsonAsync(Trackers, new { name = "Sensor", lifespanHours = 240 }));
        await JsonAsync(_owner, PatientRecord);
        await StoredAsync(_owner.PutAsJsonAsync(
            PatientRecord, new { preferredName = "Sam", dateOfBirth = "2015-04-03", diagnosisDate = "2019-10-11" }));
        await StoredAsync(_owner.PostAsJsonAsync(BodyWeight, new { mills = Now.ToUnixTimeMilliseconds(), weightKg = 31.5 }));
        await StoredAsync(_owner.PutAsJsonAsync($"{Registration}/trio", new
        {
            deviceToken = PhoneToken,
            bundleIdentifier = "org.example.app",
            isAPNSProduction = true,
            remoteCommands = new[] { "bolus" },
        }));
    }

    private static async Task StoredAsync(Task<HttpResponseMessage> write)
    {
        using var answer = await write;
        answer.IsSuccessStatusCode.Should().BeTrue(await answer.Content.ReadAsStringAsync());
    }

    private static async Task StoreReadingsAsync(HttpClient client, params (double Mgdl, int MinutesAgo)[] readings)
    {
        foreach (var (mgdl, minutesAgo) in readings)
            await StoreReadingAsync(client, mgdl, minutesAgo);
    }

    private static async Task StoreReadingAsync(
        HttpClient client, double mgdl, int minutesAgo, string source = "client-app", string? quality = null)
    {
        var stored = await client.PostAsJsonAsync("/api/v4/glucose/sensor", new
        {
            timestamp = Now.AddMinutes(-minutesAgo),
            mgdl,
            dataSource = source,
            device = source,
            quality,
        });
        stored.StatusCode.Should().Be(HttpStatusCode.Created, await stored.Content.ReadAsStringAsync());
    }

    private static async Task StoreCheckInAsync(HttpClient client, int minutesAgo, int? battery, string? type = null)
    {
        var stored = await client.PostAsJsonAsync("/api/v4/device-status/uploader", new[]
        {
            new { timestamp = Now.AddMinutes(-minutesAgo), app = "client-app", device = "client-app", dataSource = "client-app", battery, type },
        });
        stored.StatusCode.Should().Be(HttpStatusCode.Created, await stored.Content.ReadAsStringAsync());
    }

    private async Task<Guid> OpenAlertAsync(Guid tenantId, int daysAgo = 0)
    {
        var ruleId = Guid.CreateVersion7();
        var excursionId = Guid.CreateVersion7();
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(tenantId);
        await conn.ExecuteAsync($$"""
            INSERT INTO alert_rules (id, tenant_id, name, condition_type, condition_params, auto_resolve_enabled,
                                     severity, client_configuration, is_enabled, allow_through_dnd, scope_class,
                                     sort_order, created_at, updated_at)
            VALUES ('{{ruleId}}', '{{tenantId}}', 'Low', 'threshold', '{"direction":"below","value":70}', false,
                    'critical', '{}', true, false, 'lows', 1, now(), now());
            INSERT INTO alert_excursions (id, tenant_id, alert_rule_id, started_at)
            VALUES ('{{excursionId}}', '{{tenantId}}', '{{ruleId}}', now() - interval '{{daysAgo}} days');
            """);
        return excursionId;
    }
}
