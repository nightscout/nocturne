using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Profiles;

/// <summary>
/// A public clock face shows the alarm that is firing only when its owner turned alerts on, and the
/// clock id is the only credential it needs.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class ClockFaceAlertsIntegrationTests : ApiIntegrationTestBase
{
    private const string RuleName = "Kitchen low";

    private HttpClient _owner = null!;
    private Guid _excursionId;

    public ClockFaceAlertsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        await using var conn = await OpenPostgresAsync();
        var (ownerId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Clock Owner");
        _owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, ownerId));

        var ruleId = Guid.CreateVersion7();
        _excursionId = Guid.CreateVersion7();
        await conn.PinTenantAsync(Fixture.TenantId);
        await conn.ExecuteAsync($"""
            INSERT INTO alert_rules (id, tenant_id, name, condition_type, condition_params, auto_resolve_enabled,
                                     severity, client_configuration, is_enabled, allow_through_dnd, scope_class,
                                     sort_order, created_at, updated_at)
            VALUES ('{ruleId}', '{Fixture.TenantId}', '{RuleName}', 'threshold', '{"{}"}', false,
                    'critical', '{"{}"}', true, false, 'undirected', 1, now(), now());
            INSERT INTO alert_excursions (id, tenant_id, alert_rule_id, started_at)
            VALUES ('{_excursionId}', '{Fixture.TenantId}', '{ruleId}', now() - interval '5 minutes');
            """);
    }

    public override async Task DisposeAsync()
    {
        _owner.Dispose();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task AFaceShowingAlerts_ServesTheFiringAlarmToAnAnonymousViewer()
    {
        var faceId = await CreateFaceAsync(showAlerts: true);
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());

        using var response = await viewer.GetAsync($"/api/v4/clockfaces/{faceId}/alerts");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        var alert = JsonNode.Parse(body)!.AsArray().Single()!.AsObject();
        alert["id"]!.GetValue<string>().Should().Be(_excursionId.ToString());
        alert["ruleName"]!.GetValue<string>().Should().Be(RuleName);
        alert["acknowledged"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task The_faces_are_listed_to_a_session_and_to_an_approved_app_that_reads_glucose()
    {
        var faceId = await CreateFaceAsync(showAlerts: true);
        var minted = await _owner.PostAsJsonAsync("/api/auth/direct-grants", new { label = "reader", scopes = new[] { "glucose.read" } });
        var token = JsonNode.Parse(await minted.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();
        using var app = AuthTestHelpers.CreateBearerClient(Fixture, token);

        using var refused = await app.GetAsync("/api/v4/clockfaces");
        (await refused.Content.ReadAsStringAsync()).Should().NotContain(faceId.ToString());
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await _owner.GetStringAsync("/api/v4/clockfaces")).Should().Contain(faceId.ToString());
        foreach (var (scope, listed) in new[] { ("glucose.read", true), ("treatments.read", false) })
        {
            var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(_owner, scope: scope);
            var approved = await AuthTestHelpers.ExecutePkceFlowAsync(_owner, clientId, scope: scope);
            using var client = AuthTestHelpers.CreateBearerClient(Fixture, approved.AccessToken);
            using var response = await client.GetAsync("/api/v4/clockfaces");
            response.StatusCode.Should().Be(listed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, scope);
        }
    }

    [Fact]
    public async Task AFaceNotShowingAlerts_ServesNone()
    {
        var faceId = await CreateFaceAsync(showAlerts: false);
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());

        using var response = await viewer.GetAsync($"/api/v4/clockfaces/{faceId}/alerts");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnknownFace_IsNotFound()
    {
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());

        using var response = await viewer.GetAsync($"/api/v4/clockfaces/{Guid.NewGuid()}/alerts");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AFaceAllowedToAcknowledge_RecordsThatItSawTheAlarm()
    {
        var faceId = await CreateFaceAsync(showAlerts: true, allowMarkSeen: true);
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());

        (await viewer.PostAsync($"/api/v4/clockfaces/{faceId}/alerts/{_excursionId}/seen", null))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var clock = await viewer.GetAsync($"/api/v4/clockfaces/{faceId}/alerts");
        JsonNode.Parse(await clock.Content.ReadAsStringAsync())!.AsArray().Single()!["seenHere"]!
            .GetValue<bool>().Should().BeTrue();

        using var member = await _owner.GetAsync("/api/v4/alerts/active");
        var receipt = JsonNode.Parse(await member.Content.ReadAsStringAsync())!.AsArray()
            .Single(e => e!["id"]!.GetValue<string>() == _excursionId.ToString())!["receipts"]!
            .AsArray().Single()!;
        receipt["actorKind"]!.GetValue<string>().Should().Be("clock");
        receipt["actorLabel"]!.GetValue<string>().Should().Be("Kitchen");
    }

    [Fact]
    public async Task AFaceNotAllowedToAcknowledge_CannotRecordAReceipt()
    {
        var faceId = await CreateFaceAsync(showAlerts: true);
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());

        using var response = await viewer.PostAsync($"/api/v4/clockfaces/{faceId}/alerts/{_excursionId}/seen", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AllowingAcknowledgeWithoutShowingAlerts_IsRefused()
    {
        using var response = await _owner.PostAsJsonAsync("/api/v4/clockfaces", new
        {
            name = "Kitchen",
            config = new { rows = Array.Empty<object>(), settings = new { allowMarkSeen = true } },
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AFaceAllowedToAcknowledge_AcknowledgesForEveryone_AndTheTimelineNamesTheFaceAndNotItsLink()
    {
        var faceId = await CreateFaceAsync(showAlerts: true, allowAcknowledge: true, allowSnooze: true);
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());

        using var shown = await viewer.GetAsync($"/api/v4/clockfaces/{faceId}/alerts");
        var offered = JsonNode.Parse(await shown.Content.ReadAsStringAsync())!.AsArray().Single()!;
        offered["canAcknowledge"]!.GetValue<bool>().Should().BeTrue();
        offered["snoozeMinutes"].Should().BeNull("the alarm is urgent");
        offered["snoozeRefused"]!.GetValue<string>().Should().Be("urgent");

        using var snooze = await viewer.PostAsJsonAsync(
            $"/api/v4/clockfaces/{faceId}/alerts/{_excursionId}/snooze", new { minutes = 15 });
        snooze.StatusCode.Should().Be(HttpStatusCode.Conflict, "a clock never snoozes an urgent alarm");

        using var acknowledge = await viewer.PostAsync($"/api/v4/clockfaces/{faceId}/alerts/{_excursionId}/acknowledge", null);
        acknowledge.StatusCode.Should().Be(HttpStatusCode.NoContent, await acknowledge.Content.ReadAsStringAsync());

        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(Fixture.TenantId);
            (await conn.ScalarAsync<string>(
                    $"SELECT actor_kind || ':' || actor_label FROM alert_excursion_events WHERE alert_excursion_id = '{_excursionId}'"))
                .Should().Be("Clock:Kitchen");
            (await conn.ScalarAsync<string>(
                    $"SELECT string_agg(endpoint, ' ') FROM mutation_audit_log WHERE entity_id = '{_excursionId}'"))
                .Should().Contain("/alerts/").And.NotContain(faceId.ToString(), "a clock face's id is its public link");
            await conn.ExecuteAsync($"UPDATE alert_excursions SET ended_at = now() WHERE id = '{_excursionId}'");
        }

        using var history = await _owner.GetAsync("/api/v4/alerts/history");
        var body = await history.Content.ReadAsStringAsync();
        history.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(faceId.ToString(), "a clock face's id is its public link");
        var entry = JsonNode.Parse(body)!["items"]!.AsArray()
            .Single(e => e!["id"]!.GetValue<string>() == _excursionId.ToString())!["timeline"]!.AsArray()
            .Single(t => t!["kind"]!.GetValue<string>() == "acknowledged")!;
        entry["actorKind"]!.GetValue<string>().Should().Be("clock");
        entry["actorName"]!.GetValue<string>().Should().Be("Kitchen");
    }

    [Fact]
    public async Task AFaceNotAllowedToAcknowledge_CannotAcknowledgeOrSnooze()
    {
        var faceId = await CreateFaceAsync(showAlerts: true, allowMarkSeen: true);
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());

        (await viewer.PostAsync($"/api/v4/clockfaces/{faceId}/alerts/{_excursionId}/acknowledge", null))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await viewer.PostAsJsonAsync($"/api/v4/clockfaces/{faceId}/alerts/{_excursionId}/snooze", new { minutes = 5 }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        (await conn.ScalarAsync<bool>(
                $"SELECT acknowledged_at IS NULL FROM alert_excursions WHERE id = '{_excursionId}'"))
            .Should().BeTrue();
    }

    [Fact]
    public async Task AFaceSnoozesEveryInstanceOfAnAlarmOrNone_AndNotOneSomeoneAcknowledged()
    {
        var faceId = await CreateFaceAsync(showAlerts: true, allowAcknowledge: true, allowSnooze: true);
        var limited = await SeedWarningAsync("""{"snooze":{"maxCount":1}}""", snoozeCounts: [0, 1]);
        var open = await SeedWarningAsync(null, snoozeCounts: [0]);
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());

        using var shown = await viewer.GetAsync($"/api/v4/clockfaces/{faceId}/alerts");
        var offers = JsonNode.Parse(await shown.Content.ReadAsStringAsync())!.AsArray()
            .ToDictionary(a => Guid.Parse(a!["id"]!.GetValue<string>()), a => a!);
        offers[limited]["snoozeMinutes"].Should().BeNull();
        offers[limited]["snoozeRefused"]!.GetValue<string>().Should().Be("limit_reached");
        offers[open]["snoozeMinutes"]!.GetValue<int>().Should().Be(15);

        using var refused = await viewer.PostAsJsonAsync($"/api/v4/clockfaces/{faceId}/alerts/{limited}/snooze", new { minutes = 15 });
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(Fixture.TenantId);
            (await conn.ScalarAsync<long>(
                    $"SELECT count(*) FROM alert_instances WHERE alert_excursion_id = '{limited}' AND snoozed_until IS NOT NULL"))
                .Should().Be(0);
            (await conn.ScalarAsync<long>($"SELECT count(*) FROM alert_excursion_events WHERE alert_excursion_id = '{limited}'"))
                .Should().Be(0);
        }

        (await viewer.PostAsJsonAsync($"/api/v4/clockfaces/{faceId}/alerts/{open}/snooze", new { minutes = 15 }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await viewer.PostAsync($"/api/v4/clockfaces/{faceId}/alerts/{limited}/acknowledge", null))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await viewer.PostAsJsonAsync($"/api/v4/clockfaces/{faceId}/alerts/{limited}/snooze", new { minutes = 15 }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "nothing is offered on an alarm someone acknowledged");
    }

    [Fact]
    public async Task AnAlarmTheEngineCannotCheck_IsStillListed_WithNoActions()
    {
        var faceId = await CreateFaceAsync(showAlerts: true, allowAcknowledge: true, allowSnooze: true);
        var refused = await SeedWarningAsync(null, snoozeCounts: [-1]);
        var open = await SeedWarningAsync(null, snoozeCounts: [0]);
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());

        using var shown = await viewer.GetAsync($"/api/v4/clockfaces/{faceId}/alerts");
        var body = await shown.Content.ReadAsStringAsync();
        shown.StatusCode.Should().Be(HttpStatusCode.OK, body);

        var alerts = JsonNode.Parse(body)!.AsArray()
            .ToDictionary(a => Guid.Parse(a!["id"]!.GetValue<string>()), a => a!);
        alerts.Keys.Should().BeEquivalentTo([_excursionId, refused, open]);
        alerts[refused]["canAcknowledge"]!.GetValue<bool>().Should().BeFalse();
        alerts[refused]["snoozeMinutes"].Should().BeNull();
        alerts[refused]["snoozeRefused"].Should().BeNull();
        alerts[open]["canAcknowledge"]!.GetValue<bool>().Should().BeTrue();
        alerts[open]["snoozeMinutes"]!.GetValue<int>().Should().Be(15);
        alerts[_excursionId]["snoozeRefused"]!.GetValue<string>().Should().Be("urgent");
    }

    [Fact]
    public async Task AFacesPresses_AreLimitedToAFewAMinute()
    {
        var faceId = await CreateFaceAsync(showAlerts: true);
        using var viewer = Fixture.CreateHttpClient(new HttpClientHandler());
        var url = $"/api/v4/clockfaces/{faceId}/alerts/{_excursionId}/acknowledge";

        for (var press = 1; press <= 30; press++)
            (await viewer.PostAsync(url, null)).StatusCode.Should().Be(HttpStatusCode.NotFound, $"press {press} is within the limit");

        (await viewer.PostAsync(url, null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await viewer.GetAsync($"/api/v4/clockfaces/{faceId}/alerts")).StatusCode
            .Should().Be(HttpStatusCode.OK, "the face's reads keep their own budget");
    }

    private async Task<Guid> SeedWarningAsync(string? clientConfiguration, int[] snoozeCounts)
    {
        var ruleId = Guid.CreateVersion7();
        var excursionId = Guid.CreateVersion7();
        var configuration = (clientConfiguration ?? "{}").Replace("'", "''");
        var instances = string.Join('\n', snoozeCounts.Select(count => $"""
            INSERT INTO alert_instances (id, tenant_id, alert_excursion_id, status, triggered_at, snooze_count)
            VALUES ('{Guid.CreateVersion7()}', '{Fixture.TenantId}', '{excursionId}', 'triggered', now() - interval '5 minutes', {count});
            """));
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await conn.ExecuteAsync($"""
            INSERT INTO alert_rules (id, tenant_id, name, condition_type, condition_params, auto_resolve_enabled,
                                     severity, client_configuration, is_enabled, allow_through_dnd, scope_class,
                                     sort_order, created_at, updated_at)
            VALUES ('{ruleId}', '{Fixture.TenantId}', 'Kitchen high', 'threshold', '{"{}"}', false,
                    'warning', '{configuration}', true, false, 'undirected', 2, now(), now());
            INSERT INTO alert_excursions (id, tenant_id, alert_rule_id, started_at)
            VALUES ('{excursionId}', '{Fixture.TenantId}', '{ruleId}', now() - interval '5 minutes');
            {instances}
            """);
        return excursionId;
    }

    private async Task<Guid> CreateFaceAsync(
        bool showAlerts, bool allowMarkSeen = false, bool allowAcknowledge = false, bool allowSnooze = false)
    {
        using var response = await _owner.PostAsJsonAsync("/api/v4/clockfaces", new
        {
            name = "Kitchen",
            config = new
            {
                rows = Array.Empty<object>(),
                settings = new { showAlerts, allowMarkSeen, allowAcknowledge, allowSnooze },
            },
        });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return Guid.Parse(JsonNode.Parse(body)!["id"]!.GetValue<string>());
    }
}
