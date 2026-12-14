using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// An alert a channel on Nocturne Relay could not deliver goes to the tenant's fallback channels,
/// once per send: when the relay does not deliver at dispatch, when the relayed send is reported
/// failed, and when it has no status in time. The relay counts the sends it was handed.
/// </summary>
[Trait("Category", "Unit")]
public class AlertDeliveryServiceRelayFallbackTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();

    private readonly IDbContextFactory<NocturneDbContext> _factory =
        TestDbContextFactory.ForInMemoryDatabase($"delivery_relay_fallback_{Guid.NewGuid()}", Tenant);
    private readonly WebhookTestHarness.CapturingWebhookHandler _webhook = new();
    private readonly Mock<IInAppNotificationService> _inApp = new();
    private readonly Mock<ITenantOwnerResolver> _owners = new();
    private readonly TestRelayGate _relay = TestRelayGate.Carrying(ChannelType.DiscordChannel, ChannelType.SlackChannel);

    public AlertDeliveryServiceRelayFallbackTests()
    {
        _owners.Setup(o => o.GetOwnerSubjectIdsAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([Owner.ToString()]);
    }

    private AlertDeliveryService Service()
    {
        var services = new ServiceCollection()
            .AddSingleton(new WebhookProvider(
                WebhookTestHarness.Sender(_webhook), WebhookTestHarness.Encryption(), NullLogger<WebhookProvider>.Instance))
            .AddSingleton(_inApp.Object)
            .AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>))
            .AddSingleton<InAppProvider>()
            .BuildServiceProvider();
        var contexts = _factory.AsNocturneFactory();

        return DeliveryServices.Build(
            contexts,
            SettableTenantAccessor.Resolved(Tenant),
            providers: services,
            relay: _relay,
            fallback: new RelayFallbackChannels(new TenantAlertSettingsRepository(contexts), _owners.Object));
    }

    private static AlertRuleChannelSnapshot Discord() =>
        new(Guid.NewGuid(), Guid.NewGuid(), ChannelType.DiscordChannel, "1234567890", null, 0);

    private static AlertRuleChannelSnapshot Webhook() =>
        new(Guid.NewGuid(), Guid.NewGuid(), ChannelType.Webhook, WebhookTestHarness.Url, null, 1);

    private static AlertPayload Payload(Guid instanceId, Guid excursionId) => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Urgent low",
        Severity = AlertRuleSeverity.Critical,
        TenantId = Tenant,
        GlucoseValue = 52,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UtcNow,
        SubjectName = "Synthetic",
        ExcursionId = excursionId,
        InstanceId = instanceId,
        ActiveExcursionCount = 1,
    };

    private async Task<(Guid Instance, Guid Excursion)> SeedAsync(
        bool acknowledged = false, bool resolved = false, string fallbackChannels = "[]")
    {
        await using var db = await _factory.CreateDbContextAsync();
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertRuleId = Guid.NewGuid(),
            StartedAt = DateTime.UtcNow.AddMinutes(-30),
            AcknowledgedAt = acknowledged ? DateTime.UtcNow.AddMinutes(-1) : null,
        };
        var instance = new AlertInstanceEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertExcursionId = excursion.Id,
            TriggeredAt = excursion.StartedAt,
            ResolvedAt = resolved ? DateTime.UtcNow.AddMinutes(-1) : null,
        };
        db.AlertExcursions.Add(excursion);
        db.AlertInstances.Add(instance);
        db.Subjects.Add(new SubjectEntity { Id = Owner, Name = "Owner" });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.NewGuid(), TenantId = Tenant, SubjectId = Owner, DirectPermissions = ["*"],
        });
        db.TenantAlertSettings.Add(new TenantAlertSettingsEntity { TenantId = Tenant, FallbackChannels = fallbackChannels });
        await db.SaveChangesAsync();
        return (instance.Id, excursion.Id);
    }

    private async Task<List<AlertDeliveryEntity>> DeliveriesAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.AlertDeliveries.IgnoreQueryFilters().OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync();
    }

    private void VerifyOwnerTold(Times times) =>
        _inApp.Verify(n => n.CreateNotificationAsync(
            Owner.ToString(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
            It.IsAny<Nocturne.Core.Models.NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(), It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task A_relay_channel_while_the_relay_is_down_falls_back_to_the_owners_in_app_and_is_not_counted_against_the_relay()
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var (instance, excursion) = await SeedAsync();
        var discord = Discord();

        await Service().DispatchAsync(instance, [discord], Payload(instance, excursion), CancellationToken.None);

        var rows = await DeliveriesAsync();
        var relayed = rows.Single(d => d.AlertRuleChannelId == discord.Id);
        relayed.ViaRelay.Should().BeTrue();
        relayed.Status.Should().Be("failed");
        relayed.LastError.Should().StartWith("Not sent: Nocturne Relay is not reachable since");
        var fallback = rows.Single(d => d.FallbackForDeliveryId == relayed.Id);
        fallback.ChannelType.Should().Be(ChannelType.InApp);
        fallback.Destination.Should().Be(Owner.ToString());
        fallback.Status.Should().Be("delivered");
        fallback.FallbackReason.Should().Be(relayed.LastError);
        fallback.AlertRuleChannelId.Should().BeNull();
        VerifyOwnerTold(Times.Once());
        _relay.Sends.Should().BeEmpty("a send held back never reached the relay");
    }

    [Fact]
    public async Task A_relay_channel_while_the_relay_delivers_goes_to_the_relay_and_nothing_falls_back()
    {
        var (instance, excursion) = await SeedAsync();
        var discord = Discord();

        await Service().DispatchAsync(instance, [discord], Payload(instance, excursion), CancellationToken.None);

        var rows = await DeliveriesAsync();
        rows.Should().ContainSingle().Which.Should().Match<AlertDeliveryEntity>(d => d.ViaRelay && d.Status == "pending");
        VerifyOwnerTold(Times.Never());
    }

    [Fact]
    public async Task A_channel_not_on_the_relay_is_not_marked_and_never_falls_back()
    {
        _relay.Health = TestRelayGate.PlanEnded;
        var (instance, excursion) = await SeedAsync();

        await Service().DispatchAsync(instance, [Webhook()], Payload(instance, excursion), CancellationToken.None);

        var rows = await DeliveriesAsync();
        rows.Should().ContainSingle().Which.Should().Match<AlertDeliveryEntity>(d => !d.ViaRelay && d.Status == "delivered");
        _relay.Sends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_relay_send_reported_failed_counts_against_the_relay_and_falls_back_once_per_send()
    {
        var (instance, excursion) = await SeedAsync();
        var first = Discord();
        var second = Discord() with { ChannelType = ChannelType.SlackChannel, Destination = "C123" };
        var service = Service();
        await service.DispatchAsync(instance, [first, second], Payload(instance, excursion), CancellationToken.None);
        var sent = await DeliveriesAsync();

        await service.MarkFailedAsync(sent[0].Id, "Discord refused the message", CancellationToken.None);
        await service.MarkFailedAsync(sent[1].Id, "Slack refused the message", CancellationToken.None);

        var rows = await DeliveriesAsync();
        rows.Where(d => d.FallbackForDeliveryId != null).Should().ContainSingle()
            .Which.FallbackReason.Should().Be("Discord refused the message");
        _relay.Sends.Should().Equal(false, false);
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task A_relay_send_reported_delivered_is_counted_for_the_relay()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        await service.MarkDeliveredAsync((await DeliveriesAsync())[0].Id, "m1", null, CancellationToken.None);

        _relay.Sends.Should().Equal(true);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task An_alert_acknowledged_or_resolved_does_not_fall_back(bool acknowledged, bool resolved)
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (acknowledged)
                (await db.AlertExcursions.SingleAsync()).AcknowledgedAt = DateTime.UtcNow;
            if (resolved)
                (await db.AlertInstances.SingleAsync()).ResolvedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        await service.MarkFailedAsync((await DeliveriesAsync())[0].Id, "refused", CancellationToken.None);

        (await DeliveriesAsync()).Should().NotContain(d => d.FallbackForDeliveryId != null);
    }

    [Fact]
    public async Task A_send_that_has_a_status_does_not_fall_back_for_want_of_one()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);
        var sent = (await DeliveriesAsync())[0];
        await service.MarkDeliveredAsync(sent.Id, null, null, CancellationToken.None);

        await service.FallBackAsync(sent.Id, RelayDeliveryWatch.NoStatus, onlyWhilePending: true, CancellationToken.None);

        (await DeliveriesAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_send_with_no_status_falls_back_with_why_and_still_waits_for_its_report()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);
        var sent = (await DeliveriesAsync())[0];

        await service.FallBackAsync(sent.Id, RelayDeliveryWatch.NoStatus, onlyWhilePending: true, CancellationToken.None);

        var rows = await DeliveriesAsync();
        rows.Single(d => d.Id == sent.Id).Status.Should().Be("pending");
        rows.Single(d => d.FallbackForDeliveryId == sent.Id).FallbackReason
            .Should().Be("Nocturne Relay sent no status in 60 seconds");
    }

    [Fact]
    public async Task The_fallback_goes_to_the_channels_set_and_skips_one_the_relay_carries()
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var (instance, excursion) = await SeedAsync(fallbackChannels: $$"""
            [{"channelType":"webhook","destination":"{{WebhookTestHarness.Url}}"},
             {"channelType":"slack_channel","destination":"C42"}]
            """);

        await Service().DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        var fallback = (await DeliveriesAsync()).Where(d => d.FallbackForDeliveryId != null).ToList();
        fallback.Should().ContainSingle().Which.Should().Match<AlertDeliveryEntity>(
            d => d.ChannelType == ChannelType.Webhook && d.Status == "delivered");
        VerifyOwnerTold(Times.Never());
    }

    [Fact]
    public async Task A_resend_leaves_the_fallback_rows_of_an_earlier_send_alone()
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var (instance, excursion) = await SeedAsync();
        var discord = Discord();
        var service = Service();
        await service.DispatchAsync(instance, [discord], Payload(instance, excursion), CancellationToken.None);

        await service.DispatchAsync(instance, [discord], Payload(instance, excursion), CancellationToken.None);

        var fallback = (await DeliveriesAsync()).Where(d => d.FallbackForDeliveryId != null).ToList();
        fallback.Should().ContainSingle().Which.Status.Should().Be("delivered");
    }
}
