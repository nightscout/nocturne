using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Hubs;

/// <summary>What an alarm client hears of the requests a Nightscout client sends.</summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class AlarmHubIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly ConcurrentQueue<(string Event, NotificationBase Notify)> _heard = new();
    private Guid _tenantId;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        (await AuthenticatedClient.GetAsync("/api/v1/status")).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var conn = await OpenPostgresAsync();
        _tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
    }

    private async Task ListenAsync()
    {
        var connection = await CreateAlarmHubConnectionAsync();
        foreach (var name in new[] { "treatment_announcement", "announcement", "clear_alarm", "engine_clear_alarm", "engine_alarm", "engine_urgent_alarm" })
            connection.On<NotificationBase>(name, notify => _heard.Enqueue((name, notify)));
        await connection.StartAsync();
        await connection.InvokeAsync("Subscribe", new { secret = HashUtils.Sha256Hex(ApiIntegrationTestFixture.InstanceKey) });
    }

    private static Task HearsAsync(string what, Func<bool> heard) => Eventually.UntilAsync(what, heard);

    private async Task<Guid> SeedSoundingAsync(AlertRuleSeverity severity, int snoozeCount = 0)
    {
        var rule = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId, $"{severity}");
        var (_, instance) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, rule);
        await using var db = Fixture.CreateDbContext(_tenantId);
        await db.AlertRules.Where(r => r.Id == rule).ExecuteUpdateAsync(s => s.SetProperty(r => r.Severity, severity));
        await db.AlertInstances.Where(i => i.Id == instance).ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozeCount, snoozeCount));
        return instance;
    }

    private async Task<DateTime?> SnoozedUntilAsync(Guid instance)
    {
        await using var db = Fixture.CreateDbContext(_tenantId);
        return await db.AlertInstances.Where(i => i.Id == instance).Select(i => i.SnoozedUntil).SingleAsync();
    }

    [Fact]
    public async Task A_v1_ack_without_a_group_snoozes_the_sounding_alarms_and_names_who_did_it()
    {
        var urgent = await SeedSoundingAsync(AlertRuleSeverity.Critical);
        var warning = await SeedSoundingAsync(AlertRuleSeverity.Warning);
        await ListenAsync();

        var response = await AuthenticatedClient.GetAsync("/api/v1/notifications/ack?level=2&time=1800000");

        (response.StatusCode, await response.Content.ReadAsStringAsync()).Should().Be((HttpStatusCode.OK, "OK"));
        (await SnoozedUntilAsync(urgent)).Should().BeCloseTo(DateTime.UtcNow.AddMinutes(30), TimeSpan.FromMinutes(1));
        (await SnoozedUntilAsync(warning)).Should().NotBeNull();
        await HearsAsync("the all-clear", () => _heard.Any(h => h.Event == "engine_clear_alarm"));

        await using var db = Fixture.CreateDbContext(_tenantId);
        (await db.AlertExcursionEvents.AsNoTracking().ToListAsync()).Should().HaveCount(2)
            .And.OnlyContain(e => e.Kind == AlertExcursionEventKind.Snoozed && e.ActorId != null);
    }

    [Fact]
    public async Task A_v1_ack_that_leaves_an_alarm_sounding_is_not_answered_ok_and_clears_nothing()
    {
        var limited = await SeedSoundingAsync(AlertRuleSeverity.Critical, snoozeCount: 1000);
        await ListenAsync();

        var response = await AuthenticatedClient.GetAsync("/api/v1/notifications/ack?level=2");
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", Announcement("after the ack")))
            .EnsureSuccessStatusCode();

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await SnoozedUntilAsync(limited)).Should().BeNull();
        await HearsAsync("the announcement sent last", () => _heard.Any(h => h.Event == "treatment_announcement"));
        _heard.Should().NotContain(h => h.Event == "clear_alarm" || h.Event == "engine_clear_alarm");
    }

    private static object Announcement(string notes, DateTimeOffset? at = null) => new
    {
        eventType = "Announcement",
        isAnnouncement = true,
        notes,
        enteredBy = "Caregiver",
        created_at = (at ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
    };

    [Fact]
    public async Task An_announcement_reaches_alarm_clients_once_through_v1_v3_and_v4()
    {
        await ListenAsync();
        var now = DateTimeOffset.UtcNow;
        var first = Announcement("from v1", now.AddMinutes(-3));

        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", Announcement("old", now.AddHours(-1))))
            .EnsureSuccessStatusCode();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", first)).EnsureSuccessStatusCode();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", first)).EnsureSuccessStatusCode();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", new
        {
            eventType = "Announcement",
            isAnnouncement = true,
            notes = "from v3",
            app = "caregiver-app",
            date = now.AddMinutes(-2).ToUnixTimeMilliseconds(),
        })).EnsureSuccessStatusCode();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/observations/notes", new
        {
            timestamp = now.AddMinutes(-1),
            text = "from v4",
            eventType = "Announcement",
            isAnnouncement = true,
        })).EnsureSuccessStatusCode();

        await HearsAsync("the announcement sent last", () => _heard.Any(h => h.Notify.Message == "from v4"));
        _heard.Select(h => h.Notify.Message).Should().Equal("from v1", "from v3", "from v4");
        _heard.Should().OnlyContain(h =>
            h.Event == "treatment_announcement" && h.Notify.Level == 0 && h.Notify.IsAnnouncement
            && h.Notify.Title == "Announcement" && h.Notify.Group == "Announcement");
    }

    [Theory]
    [InlineData("/api/v1/treatments")]
    [InlineData("/api/v3/treatments")]
    public async Task A_flagged_treatment_of_another_type_reaches_alarm_clients_once_and_is_served_with_the_flag(string path)
    {
        await ListenAsync();
        var now = DateTimeOffset.UtcNow;
        Dictionary<string, object>[] uploads =
        [
            Flagged("Site Change"),
            Flagged("Temporary Target", ("targetTop", 120), ("targetBottom", 100), ("duration", 30), ("units", "mg/dl")),
            Flagged("Profile Switch", ("profile", "Day"), ("duration", 0)),
            Flagged("Temp Basal", ("absolute", 0.8), ("duration", 30)),
            Flagged("BG Check", ("glucose", 320), ("glucoseType", "Finger"), ("units", "mg/dl"), ("notes", "washed hands")),
            Flagged("Meal Bolus", ("insulin", 1.2), ("carbs", 12), ("notes", "large lunch")),
            Flagged("Caregiver Message"),
        ];

        foreach (var upload in uploads.Concat(uploads))
            (await AuthenticatedClient.PostAsJsonAsync(path, upload)).EnsureSuccessStatusCode();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", Announcement("last"))).EnsureSuccessStatusCode();

        await HearsAsync("the announcement sent last", () => _heard.Any(h => h.Notify.Message == "last"));
        _heard.Select(h => (h.Event, h.Notify.Title, h.Notify.Message)).Should().Equal(
            uploads.Select(u => ("treatment_announcement", (string)u["eventType"], (string?)u.GetValueOrDefault("notes") ?? "."))
                .Append(("treatment_announcement", "Announcement", "last")));

        var v1 = await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v1/treatments.json?count=50");
        var v3 = (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v3/treatments?limit=50")).GetProperty("result");
        foreach (var served in new[] { v1, v3 })
        {
            served.EnumerateArray().Should().OnlyContain(t => t.GetProperty("isAnnouncement").GetBoolean());
            served.EnumerateArray().Select(t => t.GetProperty("eventType").GetString()).Should()
                .BeEquivalentTo(uploads.Select(u => (string)u["eventType"]).Append("Announcement"));
        }

        Dictionary<string, object> Flagged(string eventType, params (string Name, object Value)[] fields)
        {
            now = now.AddSeconds(-20);
            var upload = new Dictionary<string, object>
            {
                ["eventType"] = eventType,
                ["isAnnouncement"] = true,
                ["enteredBy"] = "Caregiver",
                ["app"] = "caregiver-app",
                ["created_at"] = now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                ["date"] = now.ToUnixTimeMilliseconds(),
            };
            foreach (var (name, value) in fields)
                upload[name] = value;
            return upload;
        }
    }

    [Fact]
    public async Task A_flagged_meal_whose_carbs_v1_stores_apart_is_sent_once_with_its_text()
    {
        await ListenAsync();
        var now = DateTimeOffset.UtcNow;
        var meal = new
        {
            eventType = "Meal Bolus",
            insulin = 1.2,
            carbs = 12,
            preBolus = 15,
            notes = "large lunch",
            isAnnouncement = true,
            enteredBy = "Caregiver",
            created_at = now.AddMinutes(-1).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
        };

        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", meal)).EnsureSuccessStatusCode();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", meal)).EnsureSuccessStatusCode();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", Announcement("last"))).EnsureSuccessStatusCode();

        await HearsAsync("the announcement sent last", () => _heard.Any(h => h.Notify.Message == "last"));
        _heard.Select(h => (h.Notify.Title, h.Notify.Message)).Should().Equal(("Meal Bolus", "large lunch"), ("Announcement", "last"));
    }
}
