using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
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
        foreach (var name in new[] { "announcement", "clear_alarm", "engine_clear_alarm", "engine_alarm", "engine_urgent_alarm" })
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
        (await AuthenticatedClient.PostAsJsonAsync(
            "/api/v2/notifications", new { title = "after the ack", message = "after the ack", level = 0, isAnnouncement = true }))
            .EnsureSuccessStatusCode();

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await SnoozedUntilAsync(limited)).Should().BeNull();
        await HearsAsync("the announcement sent last", () => _heard.Any(h => h.Event == "announcement"));
        _heard.Should().NotContain(h => h.Event == "clear_alarm" || h.Event == "engine_clear_alarm");
    }
}
