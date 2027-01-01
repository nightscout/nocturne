using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.Alerts.Providers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The status <see cref="AlertDeliveryService"/> records for each delivery. A row marked
/// <c>delivered</c> is the only evidence that an alert reached someone, so a channel that
/// reached nobody must never be recorded that way.
/// </summary>
[Trait("Category", "Unit")]
public class AlertDeliveryServiceOutcomeTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid Member = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");

    private readonly IDbContextFactory<NocturneDbContext> _factory =
        TestDbContextFactory.ForInMemoryDatabase($"delivery_outcome_{Guid.NewGuid()}", Tenant);
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly Mock<IInAppNotificationService> _inApp = new();
    private readonly List<ServiceProvider> _providers = [];

    public void Dispose()
    {
        foreach (var provider in _providers) provider.Dispose();
    }

    private AlertDeliveryService CreateService(
        ILogger<AlertDeliveryService>? logger = null, IEngineAlarmRelay? alarmRelay = null,
        HomeAssistantProvider? homeAssistant = null, DeviceActionProvider? devices = null)
    {
        var services = new ServiceCollection();
        if (homeAssistant is not null)
            services.AddSingleton(homeAssistant);
        services.AddSingleton(_broadcast.Object);
        services.AddSingleton(_inApp.Object);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<InAppProvider>();
        services.AddSingleton(devices ?? DeviceActionProviders.WithCompanion(_factory, Tenant, _broadcast.Object));

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);

        return DeliveryServices.Build(
            _factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: provider,
            broadcast: _broadcast.Object,
            alarmRelay: alarmRelay,
            logger: logger);
    }

    private async Task<Guid> SeedInstanceAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertRuleId = Guid.NewGuid(),
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
        };
        var instance = new AlertInstanceEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertExcursionId = excursion.Id,
            TriggeredAt = excursion.StartedAt,
        };
        db.AlertExcursions.Add(excursion);
        db.AlertInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private static AlertPayload Payload(Guid instanceId) => new()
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
        ExcursionId = Guid.NewGuid(),
        InstanceId = instanceId,
        ActiveExcursionCount = 1,
    };

    private static AlertRuleChannelSnapshot Channel(ChannelType type, string destination) =>
        new(Guid.NewGuid(), Guid.NewGuid(), type, destination, null, 0,
            type == ChannelType.DeviceAction ? """{"capabilities":["notify"]}""" : null);

    private async Task<AlertDeliveryEntity> SingleDeliveryAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.AlertDeliveries.IgnoreQueryFilters().SingleAsync();
    }

    private async Task<AlertDeliveryEntity> DispatchOneAsync(AlertRuleChannelSnapshot channel)
    {
        var instanceId = await SeedInstanceAsync();
        await CreateService().DispatchAsync(instanceId, [channel], Payload(instanceId), CancellationToken.None);
        return await SingleDeliveryAsync();
    }

    [Fact]
    public async Task A_web_push_channel_is_recorded_failed_because_no_browser_receives_it()
    {
        var delivery = await DispatchOneAsync(Channel(ChannelType.WebPush, string.Empty));

        delivery.Status.Should().Be("failed");
        delivery.DeliveredAt.Should().BeNull();
        delivery.LastError.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_test_fire_through_a_web_push_channel_is_recorded_failed()
    {
        await CreateService().TestFireAsync(
            Guid.NewGuid(), [Channel(ChannelType.WebPush, string.Empty)], Payload(Guid.Empty), CancellationToken.None);

        (await SingleDeliveryAsync()).Status.Should().Be("failed");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_in_app_channel_with_no_recipient_is_recorded_failed(string destination)
    {
        var delivery = await DispatchOneAsync(Channel(ChannelType.InApp, destination));

        delivery.Status.Should().Be("failed");
        delivery.DeliveredAt.Should().BeNull();
        delivery.LastError.Should().Be("In-app channel names no recipient");
        _inApp.VerifyNoOtherCalls();
    }

    private async Task AddMemberAsync(Guid tenantId, Guid subjectId, List<string>? permissions = null)
    {
        await using var db = await _factory.CreateDbContextAsync();
        if (!await db.Subjects.AnyAsync(s => s.Id == subjectId))
            db.Subjects.Add(new SubjectEntity { Id = subjectId, Name = "Member" });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            SubjectId = subjectId,
            DirectPermissions = permissions ?? ["*"],
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_in_app_channel_naming_a_member_who_holds_no_access_creates_nothing_and_is_recorded_failed()
    {
        await AddMemberAsync(Tenant, Member, permissions: []);

        var delivery = await DispatchOneAsync(Channel(ChannelType.InApp, Member.ToString()));

        delivery.Status.Should().Be("failed");
        _inApp.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_in_app_channel_naming_someone_outside_the_tenant_creates_nothing_and_is_recorded_failed()
    {
        await AddMemberAsync(Guid.NewGuid(), Member);

        var delivery = await DispatchOneAsync(Channel(ChannelType.InApp, Member.ToString()));

        delivery.Status.Should().Be("failed");
        delivery.LastError.Should().Be("In-app recipient is not a member of this site who holds any access");
        _inApp.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_in_app_channel_naming_a_member_creates_their_notification_and_is_recorded_delivered()
    {
        await AddMemberAsync(Tenant, Member);

        var delivery = await DispatchOneAsync(Channel(ChannelType.InApp, Member.ToString()));

        delivery.Status.Should().Be("delivered");
        _inApp.Verify(n => n.CreateNotificationAsync(
            Member.ToString(),
            InAppNotificationType.AlertFiring,
            It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(),
            It.IsAny<NotificationUrgency?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(),
            It.IsAny<Dictionary<string, object>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private void ACompanionSendHitsADefect(Exception defect) =>
        _broadcast.Setup(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>())).ThrowsAsync(defect);

    private async Task<AlertRuleChannelSnapshot[]> ADefectiveChannelThenAMemberAsync()
    {
        await AddMemberAsync(Tenant, Member);
        return [Channel(ChannelType.DeviceAction, DeviceKinds.Companion), Channel(ChannelType.InApp, Member.ToString())];
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(NullReferenceException))]
    public async Task A_defect_sending_one_channel_is_logged_at_error_recorded_on_its_row_and_the_next_channel_still_goes(Type defect)
    {
        var failure = (Exception)Activator.CreateInstance(defect)!;
        ACompanionSendHitsADefect(failure);
        var channels = await ADefectiveChannelThenAMemberAsync();
        var logger = new ListLogger<AlertDeliveryService>();
        var instanceId = await SeedInstanceAsync();

        await CreateService(logger).DispatchAsync(instanceId, channels, Payload(instanceId), CancellationToken.None);

        await using var db = await _factory.CreateDbContextAsync();
        var rows = await db.AlertDeliveries.IgnoreQueryFilters().ToDictionaryAsync(d => d.ChannelType);
        rows[ChannelType.DeviceAction].Should().Match<AlertDeliveryEntity>(d => d.Status == "failed" && d.LastError == failure.Message);
        rows[ChannelType.InApp].Status.Should().Be("delivered");
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception == failure);
    }

    [Fact]
    public async Task A_defect_with_a_long_message_is_recorded_cut_to_the_column()
    {
        var failure = new InvalidOperationException(new string('x', ColumnLengths.AlertDelivery.LastError + 500));
        ACompanionSendHitsADefect(failure);
        var channels = await ADefectiveChannelThenAMemberAsync();
        var instanceId = await SeedInstanceAsync();

        await CreateService().DispatchAsync(instanceId, channels, Payload(instanceId), CancellationToken.None);

        await using var db = await _factory.CreateDbContextAsync();
        var row = await db.AlertDeliveries.IgnoreQueryFilters().SingleAsync(d => d.ChannelType == ChannelType.DeviceAction);
        row.LastError.Should().Be(failure.Message[..ColumnLengths.AlertDelivery.LastError]);
    }

    [Fact]
    public async Task A_defect_sending_one_channel_of_a_test_fire_is_logged_at_error_and_the_next_channel_still_goes()
    {
        var failure = new NullReferenceException();
        ACompanionSendHitsADefect(failure);
        var channels = await ADefectiveChannelThenAMemberAsync();
        var logger = new ListLogger<AlertDeliveryService>();

        await CreateService(logger).TestFireAsync(Guid.NewGuid(), channels, Payload(Guid.Empty), CancellationToken.None);

        await using var db = await _factory.CreateDbContextAsync();
        var rows = await db.AlertDeliveries.IgnoreQueryFilters().ToDictionaryAsync(d => d.ChannelType);
        rows[ChannelType.DeviceAction].Status.Should().Be("failed");
        rows[ChannelType.InApp].Status.Should().Be("delivered");
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception == failure);
    }

    [Fact]
    public async Task A_defect_sending_one_channel_of_a_dry_run_is_logged_at_error_and_the_next_channel_still_goes()
    {
        var failure = new NullReferenceException();
        ACompanionSendHitsADefect(failure);
        var channels = await ADefectiveChannelThenAMemberAsync();
        var logger = new ListLogger<AlertDeliveryService>();

        await CreateService(logger).TestFireDryRunAsync(channels, Payload(Guid.Empty), CancellationToken.None);

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception == failure);
        _inApp.Verify(n => n.CreateNotificationAsync(
            Member.ToString(),
            It.IsAny<InAppNotificationType>(),
            It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(),
            It.IsAny<NotificationUrgency?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(),
            It.IsAny<Dictionary<string, object>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_fire_cancelled_during_a_send_logs_no_error_and_tries_no_further_channel()
    {
        await AddMemberAsync(Tenant, Member);
        using var shutdown = new CancellationTokenSource();
        _broadcast.Setup(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()))
            .Returns(async () =>
            {
                await shutdown.CancelAsync();
                shutdown.Token.ThrowIfCancellationRequested();
            });
        var logger = new ListLogger<AlertDeliveryService>();
        var instanceId = await SeedInstanceAsync();

        var fire = () => CreateService(logger).DispatchAsync(
            instanceId,
            [Channel(ChannelType.DeviceAction, DeviceKinds.Companion), Channel(ChannelType.InApp, Member.ToString())],
            Payload(instanceId),
            shutdown.Token);

        await fire.Should().ThrowAsync<OperationCanceledException>();
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
        _inApp.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_channel_that_times_out_on_its_own_is_recorded_failed_and_the_next_channel_is_still_sent()
    {
        await AddMemberAsync(Tenant, Member);
        _broadcast.Setup(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()))
            .ThrowsAsync(new TaskCanceledException("The request timed out"));
        var device = Channel(ChannelType.DeviceAction, DeviceKinds.Companion);
        var inApp = Channel(ChannelType.InApp, Member.ToString());
        var instanceId = await SeedInstanceAsync();

        await CreateService().DispatchAsync(instanceId, [device, inApp], Payload(instanceId), CancellationToken.None);

        await using var db = await _factory.CreateDbContextAsync();
        var rows = await db.AlertDeliveries.IgnoreQueryFilters().ToDictionaryAsync(d => d.AlertRuleChannelId!.Value);
        rows[device.Id].Status.Should().Be("failed");
        rows[inApp.Id].Status.Should().Be("delivered");
    }

    [Fact]
    public async Task A_channel_type_with_no_provider_is_recorded_failed_rather_than_left_pending()
    {
        var delivery = await DispatchOneAsync(Channel(ChannelType.Telegram, "12345"));

        delivery.Status.Should().Be("failed");
        delivery.LastError.Should().NotBeNullOrWhiteSpace();
    }

    /// <summary>
    /// The hub sends a failed alert again when Home Assistant connects, and knows it by the error text.
    /// </summary>
    [Theory]
    [InlineData("connected", "delivered", null)]
    [InlineData("not connected", "failed", HomeAssistantProvider.NotConnected)]
    [InlineData("drops", "failed", HomeAssistantProvider.SendFailedPrefix + "hub down")]
    public async Task A_Home_Assistant_send_is_recorded_delivered_only_when_it_went_out(
        string connection, string status, string? error)
    {
        var proxy = new Mock<IClientProxy>();
        if (connection == "drops")
            proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("hub down"));
        var hub = new Mock<IHubContext<HomeAssistantHub>>();
        hub.Setup(h => h.Clients.Group(It.IsAny<string>())).Returns(proxy.Object);
        var connections = new HomeAssistantConnections();
        if (connection != "not connected")
            connections.Add(Tenant, "ha-instance", "connection-1");
        var service = CreateService(homeAssistant: new HomeAssistantProvider(
            hub.Object, connections, NullLogger<HomeAssistantProvider>.Instance));
        var instanceId = await SeedInstanceAsync();

        await service.DispatchAsync(
            instanceId, [Channel(ChannelType.HomeAssistant, "ha-instance")], Payload(instanceId), CancellationToken.None);

        var row = await SingleDeliveryAsync();
        (row.Status, row.LastError).Should().Be((status, error));
        (row.DeliveredAt is not null).Should().Be(status == "delivered");
    }

    [Fact]
    public async Task A_device_action_asks_for_the_capabilities_the_channel_was_saved_with()
    {
        var instanceId = await SeedInstanceAsync();
        var channel = Channel(ChannelType.DeviceAction, DeviceKinds.Companion) with
        {
            Metadata = """{"capabilities":["tray_flash"]}""",
        };

        await CreateService().DispatchAsync(instanceId, [channel], Payload(instanceId), CancellationToken.None);

        _broadcast.Verify(b => b.BroadcastDeviceActionAsync(
            It.Is<DeviceActionIntent>(i => i.Capabilities.SequenceEqual(new[] { "tray_flash" }))), Times.Once);
        (await SingleDeliveryAsync()).Status.Should().Be("delivered");
    }

    [Fact]
    public async Task A_device_action_with_no_device_connected_is_recorded_failed_and_still_pushed()
    {
        var service = CreateService(devices: DeviceActionProviders.Build(_factory.AsNocturneFactory(), _broadcast.Object));
        var instanceId = await SeedInstanceAsync();

        await service.DispatchAsync(
            instanceId, [Channel(ChannelType.DeviceAction, DeviceKinds.Companion)], Payload(instanceId), CancellationToken.None);

        var row = await SingleDeliveryAsync();
        (row.Status, row.LastError, row.DeliveredAt).Should().Be(("failed", DeviceActionProvider.NotConnected, null));
        _broadcast.Verify(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()), Times.Once);
    }

    [Fact]
    public async Task A_device_action_pushed_while_the_devices_cannot_be_read_stays_pending()
    {
        var unreadable = new Mock<INocturneDbContextFactory>();
        unreadable.Setup(c => c.CreateAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("The connection pool has been exhausted"));
        var service = CreateService(devices: DeviceActionProviders.Build(unreadable.Object, _broadcast.Object));
        var instanceId = await SeedInstanceAsync();

        await service.DispatchAsync(
            instanceId, [Channel(ChannelType.DeviceAction, DeviceKinds.Companion)], Payload(instanceId), CancellationToken.None);

        (await SingleDeliveryAsync()).Status.Should().Be("pending");
        _broadcast.Verify(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()), Times.Once);
    }

    [Fact]
    public async Task A_device_action_channel_naming_no_known_device_kind_is_recorded_failed()
    {
        var delivery = await DispatchOneAsync(Channel(ChannelType.DeviceAction, "no-such-kind"));

        delivery.Status.Should().Be("failed");
        delivery.LastError.Should().Be("The device_action channel names no known device kind");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_opening_dispatched_again_after_it_went_out_sounds_nothing_more(bool hasChannel)
    {
        AlertRuleChannelSnapshot[] channels = hasChannel ? [Channel(ChannelType.DeviceAction, DeviceKinds.Companion)] : [];
        var alarmRelay = new Mock<IEngineAlarmRelay>();
        var instanceId = await SeedInstanceAsync();
        var service = CreateService(alarmRelay: alarmRelay.Object);

        await service.DispatchAsync(instanceId, channels, Payload(instanceId), CancellationToken.None);
        await service.DispatchAsync(instanceId, channels, Payload(instanceId), CancellationToken.None);

        _broadcast.Verify(b => b.BroadcastAlertEventAsync(HubEvent.AlertDispatch, It.IsAny<object>()), Times.Once);
        alarmRelay.Verify(r => r.RaiseAsync(It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()), Times.Once);
        (await SingleDeliveryAsync()).Status.Should().Be(hasChannel ? "delivered" : "failed");
    }

    [Fact]
    public async Task A_rule_with_no_channels_leaves_an_anchor_that_does_not_claim_delivery()
    {
        var instanceId = await SeedInstanceAsync();

        await CreateService().DispatchAsync(instanceId, [], Payload(instanceId), CancellationToken.None);

        var anchor = await SingleDeliveryAsync();
        anchor.Status.Should().NotBe("delivered");
        anchor.DeliveredAt.Should().BeNull();
    }

    [Fact]
    public async Task A_test_fire_of_a_rule_with_no_channels_does_not_claim_delivery()
    {
        await CreateService().TestFireAsync(Guid.NewGuid(), [], Payload(Guid.Empty), CancellationToken.None);

        (await SingleDeliveryAsync()).Status.Should().NotBe("delivered");
    }

    [Fact]
    public async Task A_notice_that_a_rule_cannot_be_evaluated_records_no_device_action_delivery()
    {
        var instanceId = await SeedInstanceAsync();

        await CreateService().DispatchAsync(
            instanceId, [Channel(ChannelType.DeviceAction, "companion")],
            Payload(instanceId) with { Kind = AlertPayloadKind.Unevaluable, GlucoseValue = null },
            CancellationToken.None);

        var delivery = await SingleDeliveryAsync();
        delivery.ChannelType.Should().NotBe(ChannelType.DeviceAction, "an actuation is a glucose alarm on the device");
        delivery.Status.Should().Be("failed", "the notice reached no one");
        delivery.LastError.Should().Contain("No channel of the rule carries");
    }

    [Theory]
    [InlineData(AlertPayloadKind.Unevaluable, "No channel of the rule carries a notice that it cannot be evaluated")]
    [InlineData(AlertPayloadKind.Held, "No channel of the rule carries a notice that it has waited for usable data")]
    [InlineData(AlertPayloadKind.HeldClosed, "No channel of the rule carries a notice that it has waited for usable data")]
    [InlineData(AlertPayloadKind.PartlyUnevaluable, "No channel of the rule carries a notice that its auto-resolve or smart-snooze conditions cannot be evaluated")]
    [InlineData(AlertPayloadKind.RepeatUnevaluable, "No channel of the rule carries a notice that its repeat settings cannot be evaluated")]
    [InlineData(AlertPayloadKind.NoLevelZeroChannel, "No channel of the rule carries a notice that no level 0 channel sends")]
    [InlineData(AlertPayloadKind.OpenState, "No channel of the rule carries a notice that a state it reads has no recorded end")]
    [InlineData(AlertPayloadKind.ForecastOff, "No channel of the rule carries a notice that a setting its forecast needs is not set")]
    public async Task A_notice_with_only_device_action_channels_names_its_own_kind(AlertPayloadKind kind, string error)
    {
        var instanceId = await SeedInstanceAsync();

        await CreateService().DispatchAsync(
            instanceId, [Channel(ChannelType.DeviceAction, "companion")],
            Payload(instanceId) with { Kind = kind, GlucoseValue = null },
            CancellationToken.None);

        (await SingleDeliveryAsync()).LastError.Should().Be(error);
    }

    [Fact]
    public async Task A_notice_that_a_rule_cannot_be_evaluated_is_not_broadcast_to_the_alerts_hub()
    {
        var instanceId = await SeedInstanceAsync();

        await CreateService().DispatchAsync(
            instanceId, [Channel(ChannelType.InApp, Member.ToString())],
            Payload(instanceId) with { Kind = AlertPayloadKind.Unevaluable, GlucoseValue = null },
            CancellationToken.None);

        _broadcast.Verify(b => b.BroadcastAlertEventAsync(HubEvent.AlertDispatch, It.IsAny<object>()), Times.Never);
        (await SingleDeliveryAsync()).ChannelType.Should().Be(ChannelType.InApp);
    }

    [Fact]
    public async Task A_test_fire_through_a_stopped_channel_is_recorded_failed_with_the_stop()
    {
        var stopsAt = DateTime.UtcNow.AddMinutes(-1);
        var stopped = Channel(ChannelType.DiscordChannel, "1234567890123456789") with
        {
            AddedBySubjectId = Member,
            StopsAt = stopsAt,
        };

        await CreateService().TestFireAsync(Guid.NewGuid(), [stopped], Payload(Guid.Empty), CancellationToken.None);

        var delivery = await SingleDeliveryAsync();
        delivery.IsTest.Should().BeTrue();
        delivery.Status.Should().Be("failed");
        delivery.LastError.Should().StartWith($"Stopped at {stopsAt:O}");
    }

    [Fact]
    public async Task A_test_fire_through_a_direct_message_no_member_has_linked_is_recorded_failed_with_no_recipient()
    {
        await CreateService().TestFireAsync(
            Guid.NewGuid(), [Channel(ChannelType.DiscordDm, "1234567890123456789")], Payload(Guid.Empty), CancellationToken.None);

        var delivery = await SingleDeliveryAsync();
        delivery.Status.Should().Be("failed");
        delivery.LastError.Should().StartWith("No recipient");
    }

    [Fact]
    public async Task A_dry_run_reports_a_channel_it_did_not_send_and_records_nothing()
    {
        var notSent = await CreateService().TestFireDryRunAsync(
            [Channel(ChannelType.WebPush, string.Empty), Channel(ChannelType.DiscordDm, "1234567890123456789")],
            Payload(Guid.Empty), CancellationToken.None);

        notSent.Should().Equal(
            new AlertChannelNotSent(0, ChannelType.WebPush, AlertChannelState.NoRecipient),
            new AlertChannelNotSent(1, ChannelType.DiscordDm, AlertChannelState.NoRecipient));
        await using var db = await _factory.CreateDbContextAsync();
        (await db.AlertDeliveries.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_test_fire_of_a_saved_rule_reports_the_channel_it_did_not_send_and_still_sends_to_the_rest()
    {
        await AddMemberAsync(Tenant, Member);
        var stopped = Channel(ChannelType.DiscordChannel, "1234567890123456789") with
        {
            AddedBySubjectId = Member,
            StopsAt = DateTime.UtcNow.AddMinutes(-1),
        };

        var fired = await CreateService().TestFireAsync(
            Guid.NewGuid(), [stopped, Channel(ChannelType.InApp, Member.ToString())], Payload(Guid.Empty), CancellationToken.None);

        fired.NotSent.Should().Equal(new AlertChannelNotSent(0, ChannelType.DiscordChannel, AlertChannelState.Stopped));
        await using var db = await _factory.CreateDbContextAsync();
        var rows = await db.AlertDeliveries.IgnoreQueryFilters().Where(d => d.AlertInstanceId == fired.InstanceId).ToListAsync();
        rows.Single(d => d.ChannelType == ChannelType.InApp).Status.Should().Be("delivered");
        rows.Single(d => d.ChannelType == ChannelType.DiscordChannel).Status.Should().Be("failed");
    }

    [Fact]
    public async Task A_test_fire_of_a_saved_rule_whose_channels_all_deliver_reports_none_not_sent()
    {
        await AddMemberAsync(Tenant, Member);

        var fired = await CreateService().TestFireAsync(
            Guid.NewGuid(), [Channel(ChannelType.InApp, Member.ToString())], Payload(Guid.Empty), CancellationToken.None);

        fired.NotSent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_test_fire_of_a_saved_rule_and_a_dry_run_report_the_same_channels_not_sent()
    {
        var channels = new[]
        {
            Channel(ChannelType.WebPush, string.Empty),
            Channel(ChannelType.DiscordDm, "1234567890123456789"),
        };

        var fired = await CreateService().TestFireAsync(Guid.NewGuid(), channels, Payload(Guid.Empty), CancellationToken.None);
        var dryRun = await CreateService().TestFireDryRunAsync(channels, Payload(Guid.Empty), CancellationToken.None);

        fired.NotSent.Should().Equal(dryRun).And.HaveCount(2);
    }

    [Theory]
    [InlineData("pending", null, "delivered")]
    [InlineData("failed", "wamid.1", "failed")]
    [InlineData("failed", "wamid.0", "delivered")]
    [InlineData("failed", null, "delivered")]
    public async Task A_report_of_the_send_keeps_only_a_failure_reported_for_the_same_message(
        string before, string? failedMessageId, string after)
    {
        var deliveryId = await SeedWhatsAppDeliveryAsync(before, failedMessageId);

        await CreateService().MarkDeliveredAsync(deliveryId, "wamid.1", null, CancellationToken.None);

        await using var read = await _factory.CreateDbContextAsync();
        var row = await read.AlertDeliveries.SingleAsync(d => d.Id == deliveryId);
        row.Status.Should().Be(after);
    }

    [Fact]
    public async Task A_failure_of_a_sent_message_records_the_message_with_the_error()
    {
        var deliveryId = await SeedWhatsAppDeliveryAsync("delivered", "wamid.1");

        await CreateService().MarkSentMessageFailedAsync(deliveryId, "wamid.1", "the window is closed", ChatSendFailure.Refused, CancellationToken.None);

        await using var read = await _factory.CreateDbContextAsync();
        var row = await read.AlertDeliveries.SingleAsync(d => d.Id == deliveryId);
        row.Status.Should().Be("failed");
        row.LastError.Should().Be("the window is closed");
        row.PlatformMessageId.Should().Be("wamid.1");
        row.RetryCount.Should().Be(1);
    }

    [Fact]
    public async Task A_failure_of_a_sent_message_with_a_long_error_records_it_cut_to_the_column()
    {
        var deliveryId = await SeedWhatsAppDeliveryAsync("delivered", "wamid.1");
        var error = new string('e', ColumnLengths.AlertDelivery.LastError + 1);

        await CreateService().MarkSentMessageFailedAsync(deliveryId, "wamid.1", error, ChatSendFailure.Refused, CancellationToken.None);

        await using var read = await _factory.CreateDbContextAsync();
        (await read.AlertDeliveries.SingleAsync(d => d.Id == deliveryId)).LastError
            .Should().Be(error[..ColumnLengths.AlertDelivery.LastError]);
    }

    [Fact]
    public async Task A_long_error_is_not_cut_inside_a_surrogate_pair()
    {
        var deliveryId = await SeedWhatsAppDeliveryAsync("delivered", "wamid.1");
        var cap = ColumnLengths.AlertDelivery.LastError;
        var error = new string('e', cap - 1) + char.ConvertFromUtf32(0x1F600) + "tail";

        await CreateService().MarkSentMessageFailedAsync(deliveryId, "wamid.1", error, ChatSendFailure.Refused, CancellationToken.None);

        await using var read = await _factory.CreateDbContextAsync();
        (await read.AlertDeliveries.SingleAsync(d => d.Id == deliveryId)).LastError
            .Should().Be(new string('e', cap - 1));
    }

    [Fact]
    public async Task A_failure_of_a_sent_message_marks_only_its_own_delivery_and_outlasts_the_report_that_it_was_sent()
    {
        var other = await SeedWhatsAppDeliveryAsync("delivered", "wamid.0");
        var failed = await SeedWhatsAppDeliveryAsync("pending", null);
        var service = CreateService();

        await service.MarkSentMessageFailedAsync(failed, "wamid.1", "the window is closed", ChatSendFailure.Refused, CancellationToken.None);
        await service.MarkDeliveredAsync(failed, "wamid.1", null, CancellationToken.None);

        await using var read = await _factory.CreateDbContextAsync();
        var rows = await read.AlertDeliveries.ToDictionaryAsync(d => d.Id);
        (rows[failed].Status, rows[failed].LastError).Should().Be(("failed", "the window is closed"));
        (rows[other].Status, rows[other].PlatformMessageId).Should().Be(("delivered", "wamid.0"));
    }

    [Theory]
    [InlineData("wamid.9", "thread-9")]
    [InlineData(null, null)]
    public async Task A_late_delivered_report_replaces_an_earlier_failure_and_stores_the_message_ids_it_names(
        string? messageId, string? threadId)
    {
        var deliveryId = await SeedWhatsAppDeliveryAsync("failed", null);

        await CreateService().MarkDeliveredAsync(deliveryId, messageId, threadId, CancellationToken.None);

        await using var read = await _factory.CreateDbContextAsync();
        var row = await read.AlertDeliveries.SingleAsync(d => d.Id == deliveryId);
        (row.Status, row.PlatformMessageId, row.PlatformThreadId, row.LastError)
            .Should().Be(("delivered", messageId, threadId, null));
        row.DeliveredAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData("delivered", "delivered")]
    [InlineData("failed", "failed")]
    [InlineData("pending", "failed")]
    public async Task A_failure_report_changes_only_a_pending_delivery(string before, string after)
    {
        var deliveryId = await SeedWhatsAppDeliveryAsync(before, null);

        await CreateService().MarkFailedAsync(deliveryId, "the web app stopped", ChatSendFailure.Refused, CancellationToken.None);

        await using var read = await _factory.CreateDbContextAsync();
        var row = await read.AlertDeliveries.SingleAsync(d => d.Id == deliveryId);
        row.Status.Should().Be(after);
        row.LastError.Should().Be(before == "pending" ? "the web app stopped" : before == "failed" ? "a failure" : null);
        row.RetryCount.Should().Be(before == "pending" ? 1 : 0);
    }

    private async Task<Guid> SeedWhatsAppDeliveryAsync(string status, string? platformMessageId)
    {
        var instanceId = await SeedInstanceAsync();
        var deliveryId = Guid.CreateVersion7();
        await using var db = await _factory.CreateDbContextAsync();
        db.AlertDeliveries.Add(new AlertDeliveryEntity
        {
            Id = deliveryId,
            TenantId = Tenant,
            AlertInstanceId = instanceId,
            ChannelType = ChannelType.WhatsAppDm,
            Destination = "61400000000",
            Payload = "{}",
            Status = status,
            LastError = status == "failed" ? "a failure" : null,
            PlatformMessageId = platformMessageId,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return deliveryId;
    }
}
