using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Monitoring;

/// <summary>
/// Integration tests for the alert lifecycle endpoints at
/// <c>/api/v4/alerts</c> covering active alerts, acknowledgement,
/// snooze, history, and delivery workflows.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class AlertLifecycleIntegrationTests : ApiIntegrationTestBase
{
    private Guid _tenantId;
    private string _accessToken = null!;

    public AlertLifecycleIntegrationTests(
        ApiIntegrationTestFixture fixture,
        ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        // Provision the tenant
        using var client = CreateAuthenticatedClient();
        var response = await client.GetAsync("/api/v1/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK, "tenant provisioning request should succeed");

        // Seed a subject for the alert lifecycle tests
        await using var conn = await OpenPostgresAsync();

        _tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        (_, _accessToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, _tenantId, "AlertLifecycle Test User");

        Log($"Seeded tenant {_tenantId}");
    }

    [Fact]
    public async Task GetActiveAlerts_NoExcursions_ReturnsEmpty()
    {
        // Arrange
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        // Act
        var response = await client.GetAsync("/api/v4/alerts/active");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);

        body.ValueKind.Should().Be(JsonValueKind.Array);
        body.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task GetActiveAlerts_WithSeededExcursion_ReturnsIt()
    {
        // Arrange
        await using var conn = await OpenPostgresAsync();

        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId);
        var (excursionId, _) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, ruleId);

        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        // Act
        var response = await client.GetAsync("/api/v4/alerts/active");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);

        body.ValueKind.Should().Be(JsonValueKind.Array);
        body.GetArrayLength().Should().BeGreaterThanOrEqualTo(1);

        var excursion = body.EnumerateArray()
            .First(e => e.GetProperty("id").GetString() == excursionId.ToString());
        excursion.GetProperty("alertRuleId").GetString().Should().Be(ruleId.ToString());
    }

    [Fact]
    public async Task GetActiveAlerts_ServesWhetherTheCallersAcknowledgementReachesEveryone()
    {
        await using var conn = await OpenPostgresAsync();
        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId);
        var (excursionId, _) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, ruleId);
        var (_, readerToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, _tenantId, "AlertLifecycle Reader", [Scope.AlertsRead]);
        var (ownerId, extensionToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, _tenantId, "AlertLifecycle Extension");
        await using (var transaction = await conn.BeginTransactionAsync())
        {
            await conn.PinTenantAsync(_tenantId, local: true);
            var narrowed = await conn.ExecuteAsync(
                "UPDATE oauth_grants SET scopes = @scopes WHERE subject_id = @subject;",
                ("scopes", new[] { Scope.GlucoseRead, Scope.TreatmentsRead, Scope.AlertsRead, Scope.DeviceNotify }),
                ("subject", ownerId));
            await transaction.CommitAsync();
            narrowed.Should().Be(1);
        }

        async Task<bool> AcknowledgesForEveryone(string token)
        {
            using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
            var active = JsonSerializer.Deserialize<JsonElement>(
                await client.GetStringAsync("/api/v4/alerts/active"));
            return active.EnumerateArray()
                .Single(e => e.GetProperty("id").GetGuid() == excursionId)
                .GetProperty("acknowledgesForEveryone").GetBoolean();
        }

        (await AcknowledgesForEveryone(_accessToken)).Should().BeTrue();
        (await AcknowledgesForEveryone(extensionToken)).Should().BeTrue(
            "an owner's extension holds only device.notify, and the membership behind it holds alerts.readwrite");
        (await AcknowledgesForEveryone(readerToken)).Should().BeFalse(
            "a member without alerts.readwrite only mutes the alert for themselves");
    }

    [Fact]
    public async Task AcknowledgeAlerts_SetsAcknowledgedTimestamp()
    {
        // Arrange
        await using var conn = await OpenPostgresAsync();

        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId);
        await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, ruleId);

        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        // Act
        var ackResponse = await client.PostAsJsonAsync("/api/v4/alerts/acknowledge",
            new { acknowledgedBy = "test-user" });

        // Assert
        ackResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var activeResponse = await client.GetAsync("/api/v4/alerts/active");
        activeResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await activeResponse.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);

        // All active excursions should now have acknowledgedAt set
        foreach (var excursion in body.EnumerateArray())
        {
            excursion.GetProperty("acknowledgedAt").ValueKind.Should().NotBe(JsonValueKind.Null,
                "acknowledgedAt should be set after acknowledgement");
        }
    }

    [Fact]
    public async Task SnoozeInstance_ValidInstance_Returns204()
    {
        // Arrange
        await using var conn = await OpenPostgresAsync();

        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId);
        var (_, instanceId) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, ruleId);

        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        // Act
        var response = await client.PostAsJsonAsync(
            $"/api/v4/alerts/instances/{instanceId}/snooze",
            new { minutes = 30 });

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task SnoozeInstance_IsReportedOnActiveAlerts()
    {
        await using var conn = await OpenPostgresAsync();

        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId);
        var (excursionId, instanceId) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, ruleId);

        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var before = DateTime.UtcNow;

        var snooze = await client.PostAsJsonAsync(
            $"/api/v4/alerts/instances/{instanceId}/snooze",
            new { minutes = 30 });
        snooze.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var active = JsonSerializer.Deserialize<JsonElement>(
            await client.GetStringAsync("/api/v4/alerts/active"));
        var excursion = active.EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == excursionId);

        excursion.GetProperty("snoozedUntil").GetDateTime().Should()
            .BeCloseTo(before.AddMinutes(30), TimeSpan.FromMinutes(1));
        excursion.GetProperty("acknowledgedAt").ValueKind.Should().Be(JsonValueKind.Null);
        var instance = excursion.GetProperty("activeInstances").EnumerateArray().Single();
        instance.GetProperty("snoozedUntil").ValueKind.Should().Be(JsonValueKind.String);
        instance.GetProperty("snoozeCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task SnoozeInstance_MaxSnoozesExceeded_Returns409()
    {
        // Arrange
        await using var conn = await OpenPostgresAsync();

        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId);
        var (_, instanceId) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, ruleId);

        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        for (var i = 0; i < RustAlertEngine.SnoozePolicy(null).MaxCount; i++)
        {
            var snoozeResponse = await client.PostAsJsonAsync(
                $"/api/v4/alerts/instances/{instanceId}/snooze",
                new { minutes = 30 });
            snoozeResponse.StatusCode.Should().Be(HttpStatusCode.NoContent,
                $"snooze attempt {i + 1} should succeed");
        }

        // Act
        var response = await client.PostAsJsonAsync(
            $"/api/v4/alerts/instances/{instanceId}/snooze",
            new { minutes = 30 });

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task SnoozeInstance_NonexistentInstance_Returns404()
    {
        // Arrange
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var randomId = Guid.NewGuid();

        // Act
        var response = await client.PostAsJsonAsync(
            $"/api/v4/alerts/instances/{randomId}/snooze",
            new { minutes = 30 });

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetAlertHistory_ReturnsPaginatedResults()
    {
        // Arrange
        await using var conn = await OpenPostgresAsync();

        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId);
        var (excursionId, _) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, ruleId);

        // Close the excursion so it appears in history
        await conn.PinTenantAsync(_tenantId);

        await conn.ExecuteAsync("UPDATE alert_excursions SET ended_at = now() WHERE id = @excursionId;", ("excursionId", excursionId));

        await conn.ExecuteAsync(
            "UPDATE alert_instances SET status = 'resolved', resolved_at = now() WHERE alert_excursion_id = @excursionId;",
            ("excursionId", excursionId));

        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        // Act
        var response = await client.GetAsync("/api/v4/alerts/history?page=1&pageSize=10");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);

        body.GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        body.GetProperty("items").GetArrayLength().Should().BeGreaterThanOrEqualTo(1);

        var item = body.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("id").GetString() == excursionId.ToString());
        item.GetProperty("endedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task DeliveryLifecycle_PendingToDelivered()
    {
        // Arrange
        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId);
        var (_, instanceId) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, ruleId);

        // A pending delivery on the rule's channel
        var deliveryId = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(_tenantId))
        {
            var channel = await db.AlertRuleChannels.SingleAsync(c => c.AlertRuleId == ruleId);
            db.AlertDeliveries.Add(new AlertDeliveryEntity
            {
                Id = deliveryId,
                TenantId = _tenantId,
                AlertInstanceId = instanceId,
                AlertRuleChannelId = channel.Id,
                ChannelType = channel.ChannelType,
                Destination = channel.Destination,
                Payload = """{"alertType":"threshold"}""",
                Status = "pending",
            });
            await db.SaveChangesAsync();
        }

        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        // Act
        var response = await client.PostAsJsonAsync(
            $"/api/v4/alerts/deliveries/{deliveryId}/delivered",
            new { platformMessageId = "msg-123", platformThreadId = "thread-456" });

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_history_clamped_bot_marks_the_deliveries_of_an_open_alert_however_old()
    {
        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId);
        var (excursionId, openInstanceId) = await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, ruleId);

        var threeDaysAgo = DateTime.UtcNow.AddDays(-3);
        var delivered = Guid.CreateVersion7();
        var failed = Guid.CreateVersion7();
        var ofAnAlertResolvedTwoDaysAgo = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(_tenantId))
        {
            var resolved = new AlertInstanceEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _tenantId,
                AlertExcursionId = excursionId,
                TriggeredAt = DateTime.UtcNow.AddDays(-4),
                ResolvedAt = DateTime.UtcNow.AddDays(-2),
                Status = "resolved",
            };
            db.AlertInstances.Add(resolved);
            AlertDeliveryEntity Pending(Guid id, Guid instanceId) => new()
            {
                Id = id,
                TenantId = _tenantId,
                AlertInstanceId = instanceId,
                ChannelType = ChannelType.DiscordDm,
                Destination = "discord-user",
                Status = "pending",
                CreatedAt = threeDaysAgo,
            };
            db.AlertDeliveries.AddRange(
                Pending(delivered, openInstanceId),
                Pending(failed, openInstanceId),
                Pending(ofAnAlertResolvedTwoDaysAgo, resolved.Id));
            await db.SaveChangesAsync();
        }

        using var bot = await CreateHistoryClampedClientAsync("Clamped Bot", _tenantId);
        (await bot.PostAsJsonAsync($"/api/v4/alerts/deliveries/{delivered}/delivered", new { platformMessageId = "msg-1" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await bot.PostAsJsonAsync($"/api/v4/alerts/deliveries/{failed}/failed", new { error = "rate limited" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await bot.PostAsJsonAsync($"/api/v4/alerts/deliveries/{ofAnAlertResolvedTwoDaysAgo}/delivered", new { platformMessageId = "msg-2" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        await using var check = Fixture.CreateDbContext(_tenantId);
        var rows = await check.AlertDeliveries.AsNoTracking()
            .Where(d => d.Id == delivered || d.Id == failed || d.Id == ofAnAlertResolvedTwoDaysAgo)
            .ToDictionaryAsync(d => d.Id);
        rows[delivered].Status.Should().Be("delivered");
        rows[delivered].PlatformMessageId.Should().Be("msg-1");
        rows[failed].Status.Should().Be("failed");
        rows[failed].RetryCount.Should().Be(1);
        rows[ofAnAlertResolvedTwoDaysAgo].Status.Should().Be("pending",
            "a delivery of an alert resolved before the window is outside what a clamped caller reads");
    }
}
