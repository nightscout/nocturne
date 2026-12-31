using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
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

    private AlertDeliveryService Service(IRelayFallbackChannels? fallback = null)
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
            fallback: fallback ?? Fallback());
    }

    private RelayFallbackChannels Fallback() =>
        new(new TenantAlertSettingsRepository(_factory.AsNocturneFactory(), TimeProvider.System), _owners.Object, WebhookTestHarness.Encryption(), TimeProvider.System);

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
        var alert = await AddAlertAsync(acknowledged, resolved);
        await using var db = await _factory.CreateDbContextAsync();
        db.Subjects.Add(new SubjectEntity { Id = Owner, Name = "Owner" });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            SubjectId = Owner,
            DirectPermissions = ["*"],
        });
        db.TenantAlertSettings.Add(new TenantAlertSettingsEntity { TenantId = Tenant, FallbackChannels = fallbackChannels });
        await db.SaveChangesAsync();
        return alert;
    }

    private async Task<(Guid Instance, Guid Excursion)> AddAlertAsync(bool acknowledged = false, bool resolved = false)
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
        await db.SaveChangesAsync();
        return (instance.Id, excursion.Id);
    }

    /// <summary>Adds a delivery of the alert, a pending send through the relay unless <paramref name="shape"/> changes it.</summary>
    private async Task<AlertDeliveryEntity> AddDeliveryAsync(Guid instance, Action<AlertDeliveryEntity>? shape = null)
    {
        var row = new AlertDeliveryEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            AlertInstanceId = instance,
            ChannelType = ChannelType.DiscordChannel,
            Destination = "1234567890",
            Payload = System.Text.Json.JsonSerializer.Serialize(Payload(instance, Guid.NewGuid())),
            Status = "pending",
            CreatedAt = DateTime.UtcNow.AddMinutes(-2),
            ViaRelay = true,
        };
        shape?.Invoke(row);
        await using var db = await _factory.CreateDbContextAsync();
        db.AlertDeliveries.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private Task<AlertDeliveryEntity> AddUnsentFallbackAsync(Guid instance, Guid recipient) =>
        AddDeliveryAsync(instance, d =>
        {
            d.ChannelType = ChannelType.InApp;
            d.Destination = recipient.ToString();
            d.ViaRelay = false;
            d.FallbackForDeliveryId = Guid.CreateVersion7();
            d.FallbackReason = "no_status";
        });

    private async Task<List<AlertDeliveryEntity>> DeliveriesAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.AlertDeliveries.IgnoreQueryFilters().OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync();
    }

    private void VerifyOwnerTold(Times times) => VerifyTold(Owner, times);

    private void VerifyTold(Guid recipient, Times times) =>
        _inApp.Verify(n => n.CreateNotificationAsync(
            recipient.ToString(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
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
        relayed.LastError.Should().Contain("Nocturne Relay stopped at");
        relayed.FallbackReason.Should().Be("not_reachable");
        var fallback = rows.Single(d => d.FallbackForDeliveryId == relayed.Id);
        fallback.ChannelType.Should().Be(ChannelType.InApp);
        fallback.Destination.Should().Be(Owner.ToString());
        fallback.Status.Should().Be("delivered");
        fallback.FallbackReason.Should().Be("not_reachable");
        fallback.AlertRuleChannelId.Should().BeNull();
        VerifyOwnerTold(Times.Once());
        _relay.Sends.Should().BeEmpty("a send held back never reached the relay");
    }

    [Theory]
    [InlineData("shared", true)]
    [InlineData(null, false)]
    public async Task A_fallback_webhook_is_signed_with_the_secret_it_was_given(string? secret, bool signed)
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var (instance, excursion) = await SeedAsync();
        await Fallback().SaveAsync([new(ChannelType.Webhook, WebhookTestHarness.Url, Secret: secret)], null, CancellationToken.None);

        await Service().DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        _webhook.CapturedBody.Should().NotBeNull();
        _webhook.Signature.Should().Be(signed ? WebhookSignature.Create("shared", _webhook.CapturedBody!, _webhook.Timestamp) : null);
    }

    [Fact]
    public async Task A_fallback_webhook_the_sweep_sends_is_signed_too()
    {
        var (instance, _) = await SeedAsync();
        await Fallback().SaveAsync([new(ChannelType.Webhook, WebhookTestHarness.Url, Secret: "shared")], null, CancellationToken.None);
        var unsent = await AddDeliveryAsync(instance, d =>
        {
            d.ChannelType = ChannelType.Webhook;
            d.Destination = WebhookTestHarness.Url;
            d.ViaRelay = false;
            d.FallbackForDeliveryId = Guid.CreateVersion7();
            d.FallbackReason = "no_status";
        });

        await Service().DispatchFallbackAsync(unsent.Id, CancellationToken.None);

        _webhook.CapturedBody.Should().NotBeNull();
        _webhook.Signature.Should().NotBeNull();
    }

    [Fact]
    public async Task A_fallback_whose_channel_cannot_be_read_is_sent_by_a_later_sweep()
    {
        var (instance, _) = await SeedAsync();
        var unsent = await AddUnsentFallbackAsync(instance, Owner);
        var broken = new Mock<IRelayFallbackChannels>();
        broken.Setup(f => f.ChannelsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        await Service(broken.Object).Awaiting(s => s.DispatchFallbackAsync(unsent.Id, CancellationToken.None))
            .Should().ThrowAsync<TimeoutException>();
        VerifyOwnerTold(Times.Never());
        await Service().DispatchFallbackAsync(unsent.Id, CancellationToken.None);

        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task Of_two_secrets_stored_for_one_destination_none_is_kept()
    {
        var settings = new TenantAlertSettingsRepository(_factory.AsNocturneFactory(), TimeProvider.System);
        await settings.ChangeRelayFallbackChannelsAsync(
            null,
            (_, _) => [new(ChannelType.Webhook, WebhookTestHarness.Url, Secret: "one"), new(ChannelType.Webhook, WebhookTestHarness.Url, Secret: "two")],
            CancellationToken.None);

        await Fallback().SaveAsync([new(ChannelType.Webhook, WebhookTestHarness.Url)], null, CancellationToken.None);

        (await Fallback().ReadAsync(CancellationToken.None)).Single().Secret.Should().BeNull();
    }

    [Fact]
    public async Task A_save_stores_a_new_secret_as_ciphertext_keeps_one_not_sent_and_removes_a_blank_one()
    {
        const string other = "https://203.0.113.11/hook";
        async Task<List<string?>> SaveAsync(params RelayFallbackChannel[] channels)
        {
            await Fallback().SaveAsync(channels, null, CancellationToken.None);
            return [.. (await Fallback().ReadAsync(CancellationToken.None)).Select(c => c.Secret)];
        }

        var stored = (await SaveAsync(new RelayFallbackChannel(ChannelType.Webhook, WebhookTestHarness.Url, Secret: " shared "))).Single();
        stored.Should().NotBeNull().And.NotContain("shared");
        WebhookTestHarness.Encryption().TryDecrypt(stored!, out var plain).Should().BeTrue();
        plain.Should().Be("shared");

        (await SaveAsync(new(ChannelType.Webhook, other), new(ChannelType.Webhook, WebhookTestHarness.Url)))
            .Should().Equal(null, stored);
        (await SaveAsync(new RelayFallbackChannel(ChannelType.Webhook, WebhookTestHarness.Url, Secret: "")))
            .Should().Equal((string?)null);
    }

    /// <summary>The fallback channels carry the alert at the level of the relay channel, so no higher level is reached.</summary>
    [Fact]
    public async Task An_opening_whose_level_0_channel_the_relay_holds_does_not_go_to_a_higher_level()
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var (instance, excursion) = await SeedAsync();
        var levelOne = Webhook() with { FromLevel = 1 };

        await Service().DispatchAsync(instance, [Discord(), levelOne], Payload(instance, excursion), CancellationToken.None);

        (await DeliveriesAsync()).Should().NotContain(d => d.AlertRuleChannelId == levelOne.Id);
        VerifyOwnerTold(Times.Once());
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
    public async Task A_relay_send_the_relay_reports_failed_counts_against_the_relay_and_falls_back_once_per_send()
    {
        var (instance, excursion) = await SeedAsync();
        var first = Discord();
        var second = Discord() with { ChannelType = ChannelType.SlackChannel, Destination = "C123" };
        var service = Service();
        await service.DispatchAsync(instance, [first, second], Payload(instance, excursion), CancellationToken.None);
        var sent = await DeliveriesAsync();

        await service.MarkRelayFailedAsync(sent[0].Id, "The relay could not reach Discord", ChatSendFailure.Refused, CancellationToken.None);
        await service.MarkRelayFailedAsync(sent[1].Id, "The relay could not reach Slack", ChatSendFailure.Refused, CancellationToken.None);

        var rows = await DeliveriesAsync();
        rows.Where(d => d.FallbackForDeliveryId != null).Should().ContainSingle()
            .Which.FallbackReason.Should().Be("send_failed");
        _relay.Sends.Should().Equal(false, false);
        VerifyOwnerTold(Times.Once());
    }

    /// <summary>Each send falls back once: a repeat falls back again, and its two failures tell the owner once.</summary>
    [Fact]
    public async Task A_renotification_whose_relay_sends_fail_falls_back_once_more()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        AlertRuleChannelSnapshot[] channels =
            [Discord(), Discord() with { ChannelType = ChannelType.SlackChannel, Destination = "C123" }];
        async Task FailPendingAsync()
        {
            foreach (var sent in (await DeliveriesAsync()).Where(d => d.Status == "pending"))
                await service.MarkRelayFailedAsync(sent.Id, "The relay could not send", ChatSendFailure.Refused, CancellationToken.None);
        }

        await service.DispatchAsync(instance, channels, Payload(instance, excursion), CancellationToken.None);
        await FailPendingAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.AlertInstances.SingleAsync()).RenotifiedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        await service.RenotifyAsync(instance, channels, Payload(instance, excursion), CancellationToken.None);
        await FailPendingAsync();

        (await DeliveriesAsync()).Count(d => d.FallbackForDeliveryId != null).Should().Be(2);
        VerifyOwnerTold(Times.Exactly(2));
    }

    [Fact]
    public async Task A_destination_that_refuses_a_relay_send_falls_back_and_is_not_counted_against_the_relay()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        await service.MarkFailedAsync((await DeliveriesAsync())[0].Id, "Cannot send messages to this user", ChatSendFailure.Refused, CancellationToken.None);

        _relay.Sends.Should().BeEmpty();
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task A_failed_relay_send_records_the_fallback_it_owes_in_the_same_save()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);
        var sent = (await DeliveriesAsync())[0];
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.AlertExcursions.SingleAsync()).AcknowledgedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        await service.MarkFailedAsync(sent.Id, "refused", ChatSendFailure.Refused, CancellationToken.None);

        var row = (await DeliveriesAsync()).Single(d => d.Id == sent.Id);
        row.Status.Should().Be("failed");
        row.FallbackReason.Should().Be("send_failed", "the sweep falls back from it when this process stops first");
    }

    [Fact]
    public async Task A_relay_send_reported_delivered_is_counted_for_the_relay()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        var delivery = (await DeliveriesAsync())[0].Id;

        await service.MarkDeliveredAsync(delivery, "m1", null, CancellationToken.None);
        _relay.Sends.Should().BeEmpty("any credential of the tenant can report that");

        await service.MarkRelayDeliveredAsync(delivery, "m1", null, CancellationToken.None);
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

        await service.MarkFailedAsync((await DeliveriesAsync())[0].Id, "refused", ChatSendFailure.Refused, CancellationToken.None);

        (await DeliveriesAsync()).Should().NotContain(d => d.FallbackForDeliveryId != null);
    }

    [Fact]
    public async Task A_send_that_has_a_status_does_not_fall_back_for_want_of_one()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);
        var sent = (await DeliveriesAsync())[0];
        await service.MarkRelayDeliveredAsync(sent.Id, null, null, CancellationToken.None);

        await service.FallBackAsync(sent.Id, RelayDeliveryWatch.NoStatus, onlyWhilePending: true, CancellationToken.None);

        (await DeliveriesAsync()).Should().ContainSingle();
        _relay.Sends.Should().Equal(true);
    }

    [Fact]
    public async Task A_send_with_no_status_falls_back_with_why_and_still_waits_for_its_report()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);
        var sent = (await DeliveriesAsync())[0];

        (await service.FallBackAsync(sent.Id, RelayDeliveryWatch.NoStatus, onlyWhilePending: true, CancellationToken.None))
            .Should().BeTrue();

        var rows = await DeliveriesAsync();
        rows.Single(d => d.Id == sent.Id).Status.Should().Be("pending");
        rows.Single(d => d.FallbackForDeliveryId == sent.Id).FallbackReason
            .Should().Be("no_status");
        _relay.Sends.Should().Equal([false], "a send the relay never answers is one it failed");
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
        fallback.Should().HaveCount(2);
        fallback.Should().ContainSingle(d => d.ChannelType == ChannelType.Webhook && d.Status == "delivered");
        fallback.Should().ContainSingle(d => d.ChannelType == ChannelType.InApp && d.Destination == Owner.ToString());
        fallback.Should().NotContain(d => d.ChannelType == ChannelType.SlackChannel);
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task A_fallback_set_only_to_a_kind_the_relay_carries_still_reaches_the_owner()
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var (instance, excursion) = await SeedAsync(fallbackChannels: """[{"channelType":"slack_channel","destination":"C42"}]""");

        await Service().DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        (await DeliveriesAsync()).Where(d => d.FallbackForDeliveryId != null).Should().ContainSingle()
            .Which.Should().Match<AlertDeliveryEntity>(d => d.ChannelType == ChannelType.InApp && d.Status == "delivered");
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task An_in_app_fallback_to_someone_who_is_not_a_member_still_reaches_the_owner()
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var gone = Guid.CreateVersion7();
        var (instance, excursion) = await SeedAsync(fallbackChannels: $$"""[{"channelType":"in_app","destination":"{{gone}}"}]""");

        await Service().DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        var fallback = (await DeliveriesAsync()).Where(d => d.FallbackForDeliveryId != null).ToList();
        fallback.Single(d => d.Destination == gone.ToString()).Status.Should().Be("failed");
        fallback.Single(d => d.Destination == Owner.ToString()).Status.Should().Be("delivered");
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task With_no_fallback_and_no_owner_the_alert_records_that_no_one_was_told()
    {
        _owners.Setup(o => o.GetOwnerSubjectIdsAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var (instance, excursion) = await SeedAsync();

        await Service().DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        (await DeliveriesAsync()).Where(d => d.FallbackForDeliveryId != null).Should().ContainSingle()
            .Which.LastError.Should().Be("No fallback channel sends, and this site has no owner to tell in the app");
    }

    [Fact]
    public async Task A_snoozed_alert_does_not_fall_back_for_want_of_a_status()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.AlertInstances.SingleAsync()).SnoozedUntil = DateTime.UtcNow.AddMinutes(30);
            await db.SaveChangesAsync();
        }

        (await service.FallBackAsync((await DeliveriesAsync())[0].Id, RelayDeliveryWatch.NoStatus, onlyWhilePending: true, CancellationToken.None))
            .Should().BeFalse();

        (await DeliveriesAsync()).Should().NotContain(d => d.FallbackForDeliveryId != null);
        VerifyOwnerTold(Times.Never());
    }

    [Fact]
    public async Task A_silenced_alert_does_not_fall_back()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.AlertExcursions.SingleAsync()).SilencedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        await service.MarkFailedAsync((await DeliveriesAsync())[0].Id, "refused", ChatSendFailure.Refused, CancellationToken.None);

        (await DeliveriesAsync()).Should().NotContain(d => d.FallbackForDeliveryId != null);
    }

    [Fact]
    public async Task A_fallback_written_and_never_sent_is_sent_once_when_the_sweep_asks()
    {
        var (instance, _) = await SeedAsync();
        var unsent = await AddUnsentFallbackAsync(instance, Owner);
        var service = Service();

        await service.DispatchFallbackAsync(unsent.Id, CancellationToken.None);
        await service.DispatchFallbackAsync(unsent.Id, CancellationToken.None);

        var row = (await DeliveriesAsync()).Single(d => d.Id == unsent.Id);
        row.Status.Should().Be("delivered");
        row.DispatchedAt.Should().NotBeNull();
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task A_fallback_never_sent_expires_once_its_channel_is_no_fallback_channel()
    {
        var (instance, _) = await SeedAsync();
        var unsent = await AddUnsentFallbackAsync(instance, Guid.CreateVersion7());

        await Service().DispatchFallbackAsync(unsent.Id, CancellationToken.None);

        var row = (await DeliveriesAsync()).Single(d => d.Id == unsent.Id);
        (row.Status, row.DispatchedAt).Should().Be(("expired", null));
    }

    [Theory]
    [InlineData("pending", true)]
    [InlineData("delivered", true)]
    [InlineData("failed", false)]
    public async Task A_fallback_that_was_handed_over_or_settled_is_not_sent_again(string status, bool dispatched)
    {
        var (instance, _) = await SeedAsync();
        var fallback = await AddDeliveryAsync(instance, d =>
        {
            d.ChannelType = ChannelType.InApp;
            d.Destination = Owner.ToString();
            d.ViaRelay = false;
            d.FallbackForDeliveryId = Guid.CreateVersion7();
            d.Status = status;
            d.DispatchedAt = dispatched ? DateTime.UtcNow : null;
        });

        await Service().DispatchFallbackAsync(fallback.Id, CancellationToken.None);

        VerifyOwnerTold(Times.Never());
        (await DeliveriesAsync()).Single(d => d.Id == fallback.Id).Status.Should().Be(status);
    }

    [Theory]
    [InlineData("test")]
    [InlineData("fallback")]
    [InlineData("not a chat")]
    public async Task Only_an_alerts_own_chat_send_falls_back(string kind)
    {
        var (instance, _) = await SeedAsync();
        var row = await AddDeliveryAsync(instance, d =>
        {
            d.IsTest = kind == "test";
            d.FallbackForDeliveryId = kind == "fallback" ? Guid.CreateVersion7() : null;
            d.ChannelType = kind == "not a chat" ? ChannelType.Webhook : d.ChannelType;
            d.ViaRelay = kind != "not a chat";
        });

        (await Service().FallBackAsync(row.Id, RelayDeliveryWatch.NoStatus, onlyWhilePending: true, CancellationToken.None))
            .Should().BeFalse();

        (await DeliveriesAsync()).Should().ContainSingle();
        VerifyOwnerTold(Times.Never());
    }

    [Theory]
    [InlineData("resolved")]
    [InlineData("acknowledged")]
    [InlineData("silenced")]
    [InlineData("snoozed")]
    public async Task A_fallback_never_sent_expires_once_its_alert_is_answered(string answer)
    {
        var (instance, _) = await SeedAsync();
        var unsent = await AddUnsentFallbackAsync(instance, Owner);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var alert = await db.AlertInstances.Include(i => i.AlertExcursion).SingleAsync();
            switch (answer)
            {
                case "resolved": alert.ResolvedAt = DateTime.UtcNow; break;
                case "acknowledged": alert.AlertExcursion!.AcknowledgedAt = DateTime.UtcNow; break;
                case "silenced": alert.AlertExcursion!.SilencedAt = DateTime.UtcNow; break;
                case "snoozed": alert.SnoozedUntil = DateTime.UtcNow.AddMinutes(30); break;
            }
            await db.SaveChangesAsync();
        }

        await Service().DispatchFallbackAsync(unsent.Id, CancellationToken.None);

        var row = (await DeliveriesAsync()).Single(d => d.Id == unsent.Id);
        (row.Status, row.DispatchedAt).Should().Be(("expired", null));
        VerifyOwnerTold(Times.Never());
    }

    [Theory]
    [InlineData("delivered", true)]
    [InlineData("failed", true)]
    [InlineData("pending", true)]
    [InlineData("failed", false)]
    public async Task An_answered_alert_leaves_a_fallback_that_was_sent_or_settled_as_it_is(string status, bool dispatched)
    {
        var (instance, _) = await SeedAsync(acknowledged: true);
        var fallback = await AddUnsentFallbackAsync(instance, Owner);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var stored = await db.AlertDeliveries.SingleAsync(d => d.Id == fallback.Id);
            stored.Status = status;
            stored.DispatchedAt = dispatched ? DateTime.UtcNow : null;
            await db.SaveChangesAsync();
        }

        await Service().DispatchFallbackAsync(fallback.Id, CancellationToken.None);

        (await DeliveriesAsync()).Single(d => d.Id == fallback.Id).Status.Should().Be(status);
        VerifyOwnerTold(Times.Never());
    }

    [Fact]
    public async Task Two_sends_of_an_alert_that_fail_at_the_same_time_fall_back_once()
    {
        var (instance, _) = await SeedAsync();
        var first = await AddDeliveryAsync(instance);
        var second = await AddDeliveryAsync(instance, d => d.ChannelType = ChannelType.SlackChannel);
        var firstReads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _owners.Setup(o => o.GetOwnerSubjectIdsAsync(Tenant, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                firstReads.TrySetResult();
                await release.Task;
                return [Owner.ToString()];
            });
        var service = Service();

        var one = service.MarkRelayFailedAsync(first.Id, "failed", ChatSendFailure.Unknown, CancellationToken.None);
        await firstReads.Task.WaitAsync(Eventually.DefaultPatience);
        var two = service.MarkRelayFailedAsync(second.Id, "failed", ChatSendFailure.Unknown, CancellationToken.None);
        await Task.WhenAny(two, Task.Delay(200));
        release.SetResult();
        await Task.WhenAll(one, two).WaitAsync(Eventually.DefaultPatience);

        (await DeliveriesAsync()).Should().ContainSingle(d => d.FallbackForDeliveryId != null);
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task A_send_that_uses_a_row_again_is_marked_as_relayed_once_its_platform_moved_to_the_relay()
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var (instance, excursion) = await SeedAsync();
        var discord = Discord();
        var row = await AddDeliveryAsync(instance, d =>
        {
            d.AlertRuleChannelId = discord.Id;
            d.ViaRelay = false;
        });

        await Service().DispatchAsync(instance, [discord], Payload(instance, excursion), CancellationToken.None);

        (await DeliveriesAsync()).Single(d => d.Id == row.Id).ViaRelay.Should().BeTrue();
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task A_fallback_never_sent_goes_out_once_the_snooze_of_its_alert_has_passed()
    {
        var (instance, _) = await SeedAsync();
        var unsent = await AddUnsentFallbackAsync(instance, Owner);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.AlertInstances.SingleAsync()).SnoozedUntil = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await Service().DispatchFallbackAsync(unsent.Id, CancellationToken.None);

        (await DeliveriesAsync()).Single(d => d.Id == unsent.Id).Status.Should().Be("delivered");
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task A_chat_fallback_waiting_for_its_bot_report_is_not_sent_again_by_the_sweep()
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var (instance, excursion) = await SeedAsync(fallbackChannels: """[{"channelType":"telegram_group","destination":"-100123"}]""");
        var service = Service();

        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        var telegram = (await DeliveriesAsync()).Single(d => d.ChannelType == ChannelType.TelegramGroup);
        telegram.Status.Should().Be("pending");
        telegram.DispatchedAt.Should().NotBeNull();
        (await new AlertRepository(_factory.AsNocturneFactory())
                .GetUnsentFallbacksAsync(DateTime.UtcNow.AddSeconds(61), DateTime.UtcNow.AddHours(-1), CancellationToken.None))
            .Should().BeEmpty();

        await service.DispatchFallbackAsync(telegram.Id, CancellationToken.None);

        VerifyOwnerTold(Times.Once());
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, true)]
    [InlineData(AlertRuleSeverity.Warning, false)]
    public async Task A_send_through_the_relay_is_watched_only_for_an_urgent_or_low_alert(AlertRuleSeverity severity, bool watched)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var checkedSend = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchedDeliveries = new Mock<IAlertDeliveryService>();
        watchedDeliveries
            .Setup(d => d.FallBackAsync(It.IsAny<Guid>(), RelayDeliveryWatch.NoStatus, true, It.IsAny<CancellationToken>()))
            .Callback((Guid id, string _, bool _, CancellationToken _) => checkedSend.TrySetResult(id))
            .ReturnsAsync(false);
        var scopes = new ServiceCollection()
            .AddScoped<Nocturne.Core.Contracts.Multitenancy.ITenantAccessor>(_ => new SettableTenantAccessor())
            .AddScoped(_ => watchedDeliveries.Object)
            .BuildServiceProvider();
        var watch = new RelayDeliveryWatch(
            scopes.GetRequiredService<IServiceScopeFactory>(), clock, Mock.Of<IRuleScopeClassifier>(), NullLogger<RelayDeliveryWatch>.Instance);
        var (instance, excursion) = await SeedAsync();
        var service = DeliveryServices.Build(
            _factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: new ServiceCollection().BuildServiceProvider(),
            clock: clock,
            relay: _relay,
            watch: watch);

        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion) with { Severity = severity }, CancellationToken.None);
        clock.Advance(RelayDeliveryWatch.Bound);

        var sent = (await DeliveriesAsync()).Single();
        if (watched)
            (await checkedSend.Task.WaitAsync(Eventually.DefaultPatience)).Should().Be(sent.Id);
        else
        {
            await Task.Delay(200);
            checkedSend.Task.IsCompleted.Should().BeFalse();
        }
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

    [Fact]
    public async Task A_resend_leaves_a_fallback_written_and_never_sent_for_the_sweep_to_send()
    {
        var (instance, excursion) = await SeedAsync();
        var discord = Discord();
        await AddDeliveryAsync(instance, d =>
        {
            d.AlertRuleChannelId = discord.Id;
            d.Status = "failed";
            d.FallbackReason = "send_failed";
        });
        var unsent = await AddUnsentFallbackAsync(instance, Owner);
        var service = Service();

        await service.DispatchAsync(instance, [discord], Payload(instance, excursion), CancellationToken.None);

        var row = (await DeliveriesAsync()).Single(d => d.Id == unsent.Id);
        (row.Status, row.LastError, row.DispatchedAt).Should().Be(("pending", null, null));
        await service.DispatchFallbackAsync(unsent.Id, CancellationToken.None);
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task An_alert_falls_back_whatever_an_earlier_alert_sent_and_fell_back_to()
    {
        var (earlier, _) = await AddAlertAsync(resolved: true);
        await AddDeliveryAsync(earlier, d =>
        {
            d.ChannelType = ChannelType.Webhook;
            d.Destination = WebhookTestHarness.Url;
            d.ViaRelay = false;
            d.Status = "delivered";
        });
        await AddUnsentFallbackAsync(earlier, Owner);
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(
            instance, [Discord()], Payload(instance, excursion) with { RuleName = "Night low" }, CancellationToken.None);
        var sent = (await DeliveriesAsync()).Single(d => d.AlertInstanceId == instance);

        await service.MarkRelayFailedAsync(sent.Id, "The relay could not reach Discord", ChatSendFailure.Refused, CancellationToken.None);

        var fallback = (await DeliveriesAsync()).Where(d => d.AlertInstanceId == instance && d.FallbackForDeliveryId != null)
            .Should().ContainSingle().Subject;
        (fallback.FallbackForDeliveryId, fallback.Payload, fallback.Status).Should().Be((sent.Id, sent.Payload, "delivered"));
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task Each_unsent_fallback_goes_to_its_own_recipient_and_leaves_the_others_unsent()
    {
        var otherOwner = Guid.CreateVersion7();
        var (instance, _) = await SeedAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Subjects.Add(new SubjectEntity { Id = otherOwner, Name = "Other owner" });
            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.NewGuid(),
                TenantId = Tenant,
                SubjectId = otherOwner,
                DirectPermissions = ["*"],
            });
            await db.SaveChangesAsync();
        }
        var send = await AddDeliveryAsync(instance);
        var first = await AddUnsentFallbackAsync(instance, Owner);
        var second = await AddUnsentFallbackAsync(instance, otherOwner);
        _owners.Setup(o => o.GetOwnerSubjectIdsAsync(Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Owner.ToString(), otherOwner.ToString()]);
        var service = Service();

        await service.DispatchFallbackAsync(send.Id, CancellationToken.None);
        await service.DispatchFallbackAsync(first.Id, CancellationToken.None);

        var rows = (await DeliveriesAsync()).ToDictionary(d => d.Id);
        rows[send.Id].DispatchedAt.Should().BeNull("it is no fallback");
        (rows[second.Id].Status, rows[second.Id].DispatchedAt).Should().Be(("pending", null));

        await service.DispatchFallbackAsync(second.Id, CancellationToken.None);

        VerifyOwnerTold(Times.Once());
        VerifyTold(otherOwner, Times.Once());
    }

    [Fact]
    public async Task A_relay_message_its_platform_later_reports_failed_falls_back_and_is_not_counted_against_the_relay()
    {
        var (instance, excursion) = await SeedAsync();
        var service = Service();
        await service.DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);
        var sent = (await DeliveriesAsync()).Single();
        await service.MarkRelayDeliveredAsync(sent.Id, "m1", null, CancellationToken.None);

        await service.MarkSentMessageFailedAsync(sent.Id, "m1", "The number does not use this platform", ChatSendFailure.Refused, CancellationToken.None);

        (await DeliveriesAsync()).Should().ContainSingle(d => d.FallbackForDeliveryId == sent.Id);
        VerifyOwnerTold(Times.Once());
        _relay.Sends.Should().Equal(true);
    }

    [Fact]
    public async Task A_failed_test_fire_neither_falls_back_nor_is_counted_against_the_relay()
    {
        await SeedAsync();
        var service = Service();
        await service.TestFireAsync(Guid.NewGuid(), [Discord()], Payload(Guid.Empty, Guid.Empty), CancellationToken.None);
        var sent = (await DeliveriesAsync()).Single();

        await service.MarkRelayFailedAsync(sent.Id, "The relay could not reach Discord", ChatSendFailure.Refused, CancellationToken.None);

        (await DeliveriesAsync()).Should().ContainSingle().Which.Status.Should().Be("failed");
        VerifyOwnerTold(Times.Never());
        _relay.Sends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_relay_channel_that_goes_to_no_member_fails_and_does_not_fall_back()
    {
        var (instance, excursion) = await SeedAsync();
        var unlinked = Discord() with { ChannelType = ChannelType.DiscordDm, Destination = "1234567890123456789" };

        await Service().DispatchAsync(instance, [unlinked], Payload(instance, excursion), CancellationToken.None);

        var row = (await DeliveriesAsync()).Should().ContainSingle().Subject;
        (row.ViaRelay, row.Status, row.FallbackReason).Should().Be((true, "failed", null));
        VerifyOwnerTold(Times.Never());
    }

    /// <summary>A stored channel of a kind that is no fallback, or with no destination, must not stop the ones that are.</summary>
    [Fact]
    public async Task A_stored_fallback_that_cannot_be_used_is_left_out()
    {
        _relay.Health = TestRelayGate.PlanEnded;
        var (instance, excursion) = await SeedAsync(
            fallbackChannels: """[{"channelType":"telegram_dm","destination":"123"},{"channelType":"webhook","destination":" "}]""");

        await Service().DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        (await DeliveriesAsync()).Where(d => d.FallbackForDeliveryId != null).Should().ContainSingle()
            .Which.Destination.Should().Be(Owner.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_owner_who_is_also_a_set_fallback_channel_is_told_once(bool upperCase)
    {
        _relay.Health = TestRelayGate.PlanEnded;
        var set = upperCase ? Owner.ToString().ToUpperInvariant() : Owner.ToString();
        var (instance, excursion) = await SeedAsync(fallbackChannels: $$"""[{"channelType":"in_app","destination":"{{set}}"}]""");

        await Service().DispatchAsync(instance, [Discord()], Payload(instance, excursion), CancellationToken.None);

        (await DeliveriesAsync()).Should().ContainSingle(d => d.FallbackForDeliveryId != null);
        VerifyOwnerTold(Times.Once());
    }
}
