using Nocturne.Core.Models.Authorization;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Realtime;
using Nocturne.Connectors.Core.Models;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Unit.Services.Realtime;

/// <summary>
/// Unit tests for SignalR broadcast service to ensure WebSocket events are properly sent
/// Tests broadcasting functionality for all event types
/// </summary>
[Parity]
public class SignalRBroadcastServiceTests
{
    private readonly Mock<IHubContext<DataHub>> _mockDataHubContext;
    private readonly Mock<IHubContext<AlarmHub>> _mockAlarmHubContext;
    private readonly Mock<IHubContext<ConfigHub>> _mockConfigHubContext;
    private readonly Mock<IHubContext<AlertHub>> _mockAlertHubContext;
    private readonly Mock<IHubContext<HomeAssistantHub>> _mockHomeAssistantHubContext;
    private readonly Mock<IHubContext<OverviewHub>> _mockOverviewHubContext;
    private readonly Mock<ILogger<SignalRBroadcastService>> _mockLogger;
    private readonly Mock<IHubClients> _mockDataClients;
    private readonly Mock<IHubClients> _mockAlarmClients;
    private readonly Mock<IHubClients> _mockConfigClients;
    private readonly Mock<IHubClients> _mockAlertClients;
    private readonly Mock<IHubClients> _mockHaClients;
    private readonly Mock<IClientProxy> _mockDataGroupProxy;
    private readonly Mock<IClientProxy> _mockAlarmGroupProxy;
    private readonly Mock<IClientProxy> _mockConfigGroupProxy;
    private readonly Mock<IClientProxy> _mockAlertGroupProxy;
    private readonly Mock<IClientProxy> _mockHaProxy;
    private readonly Mock<IHubClients> _mockOverviewClients;
    private readonly Mock<IClientProxy> _mockOverviewGroupProxy;
    private readonly SignalRBroadcastService _service;
    private readonly OverlayAlarmState _overlayAlarms = new();

    public SignalRBroadcastServiceTests()
    {
        _mockDataHubContext = new Mock<IHubContext<DataHub>>();
        _mockAlarmHubContext = new Mock<IHubContext<AlarmHub>>();
        _mockConfigHubContext = new Mock<IHubContext<ConfigHub>>();
        _mockAlertHubContext = new Mock<IHubContext<AlertHub>>();
        _mockHomeAssistantHubContext = new Mock<IHubContext<HomeAssistantHub>>();
        _mockLogger = new Mock<ILogger<SignalRBroadcastService>>();
        _mockDataClients = new Mock<IHubClients>();
        _mockAlarmClients = new Mock<IHubClients>();
        _mockConfigClients = new Mock<IHubClients>();
        _mockAlertClients = new Mock<IHubClients>();
        _mockDataGroupProxy = new Mock<IClientProxy>();
        _mockAlarmGroupProxy = new Mock<IClientProxy>();
        _mockConfigGroupProxy = new Mock<IClientProxy>();
        _mockAlertGroupProxy = new Mock<IClientProxy>();

        _mockDataHubContext.Setup(x => x.Clients).Returns(_mockDataClients.Object);
        _mockAlarmHubContext.Setup(x => x.Clients).Returns(_mockAlarmClients.Object);
        _mockConfigHubContext.Setup(x => x.Clients).Returns(_mockConfigClients.Object);
        _mockAlertHubContext.Setup(x => x.Clients).Returns(_mockAlertClients.Object);
        _mockDataClients
            .Setup(x => x.Group(It.IsAny<string>()))
            .Returns(_mockDataGroupProxy.Object);
        _mockAlarmClients
            .Setup(x => x.Group(It.IsAny<string>()))
            .Returns(_mockAlarmGroupProxy.Object);
        _mockConfigClients
            .Setup(x => x.Group(It.IsAny<string>()))
            .Returns(_mockConfigGroupProxy.Object);
        _mockAlertClients
            .Setup(x => x.Group(It.IsAny<string>()))
            .Returns(_mockAlertGroupProxy.Object);
        _mockHaClients = new Mock<IHubClients>();
        _mockHaProxy = new Mock<IClientProxy>();
        _mockHomeAssistantHubContext.Setup(x => x.Clients).Returns(_mockHaClients.Object);
        _mockHaClients.Setup(x => x.Group(It.IsAny<string>())).Returns(_mockHaProxy.Object);

        _mockOverviewHubContext = new Mock<IHubContext<OverviewHub>>();
        _mockOverviewClients = new Mock<IHubClients>();
        _mockOverviewGroupProxy = new Mock<IClientProxy>();
        _mockOverviewHubContext.Setup(x => x.Clients).Returns(_mockOverviewClients.Object);
        _mockOverviewClients
            .Setup(x => x.Group(It.IsAny<string>()))
            .Returns(_mockOverviewGroupProxy.Object);

        _service = new SignalRBroadcastService(
            _mockDataHubContext.Object,
            _mockAlarmHubContext.Object,
            _mockConfigHubContext.Object,
            _mockAlertHubContext.Object,
            _mockHomeAssistantHubContext.Object,
            _mockOverviewHubContext.Object,
            SettableTenantAccessor.Resolved(),
            _overlayAlarms,
            Options.Create(new JsonHubProtocolOptions()),
            _mockLogger.Object
        );
    }

    [Fact]
    [Parity]
    public async Task BroadcastDataUpdateAsync_ShouldSendToAuthorizedGroup()
    {
        // Arrange
        var testData = new { test = "data" };

        // Act
        await _service.BroadcastDataUpdateAsync(testData);

        // Assert
        _mockDataClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:authorized"), Times.Once);
        _mockDataGroupProxy.Verify(
            x =>
                x.SendCoreAsync(
                    "dataUpdate",
                    It.Is<object[]>(args => args[0] == testData),
                    default
                ),
            Times.Once
        );
    }

    [Fact]
    public async Task BroadcastDataUpdateAsync_ShouldAlsoEmitOverviewUpdateToOverviewHubGroup()
    {
        var testData = new { test = "data" };

        await _service.BroadcastDataUpdateAsync(testData);

        _mockOverviewClients.Verify(
            x => x.Group("00000000-0000-0000-0000-000000000001:overview"),
            Times.Once);
        _mockOverviewGroupProxy.Verify(
            x => x.SendCoreAsync(
                "overviewUpdate",
                It.Is<object[]>(args =>
                    args.Length == 1 &&
                    PayloadText.Of(args[0], "overviewUpdate").Contains("00000000-0000-0000-0000-000000000001")),
                default),
            Times.Once);
    }

    [Fact]
    public async Task BroadcastDataUpdateAsync_OverviewPingFailure_DoesNotThrow()
    {
        _mockOverviewGroupProxy
            .Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), default))
            .ThrowsAsync(new Exception("overview hub down"));

        var act = () => _service.BroadcastDataUpdateAsync(new { test = "data" });

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task BroadcastDataUpdateAsync_SendsNothingToHomeAssistant()
    {
        await _service.BroadcastDataUpdateAsync(new { test = "data" });

        _mockHaProxy.Verify(
            x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BroadcastDataUpdateAsync_DataHubFailure_StillSendsOverview()
    {
        _mockDataGroupProxy
            .Setup(x => x.SendCoreAsync("dataUpdate", It.IsAny<object[]>(), default))
            .ThrowsAsync(new Exception("data hub down"));

        var act = () => _service.BroadcastDataUpdateAsync(new { test = "data" });

        await act.Should().NotThrowAsync();
        _mockOverviewGroupProxy.Verify(
            x => x.SendCoreAsync("overviewUpdate", It.IsAny<object[]>(), default),
            Times.Once);
    }

    [Fact]
    public async Task BroadcastAlertResolvedToHomeAssistantAsync_SendsOnlyToTheNamedInstancesGroups()
    {
        IReadOnlyList<string>? groups = null;
        _mockHaClients
            .Setup(x => x.Groups(It.IsAny<IReadOnlyList<string>>()))
            .Callback<IReadOnlyList<string>>(g => groups = g)
            .Returns(_mockHaProxy.Object);
        var resolved = new AlertResolvedEvent
        {
            TenantId = Guid.NewGuid(),
            ExcursionId = Guid.NewGuid(),
            AlertRuleId = Guid.NewGuid(),
            RuleName = "Urgent Low",
            ResolvedAt = DateTime.UtcNow,
            Reason = Nocturne.Core.Models.Alerts.ExcursionCloseReason.Manual,
        };

        await _service.BroadcastAlertResolvedToHomeAssistantAsync(resolved, ["kitchen-ha"]);

        groups.Should().Equal(TenantAwareHub.FormatTenantGroup("00000000-0000-0000-0000-000000000001", "ha:kitchen-ha"));
        _mockHaClients.Verify(x => x.Group(It.IsAny<string>()), Times.Never, "no instance it did not reach hears of it");
        _mockAlertClients.Verify(x => x.Group(It.IsAny<string>()), Times.Never);
        _mockHaProxy.Verify(
            x => x.SendCoreAsync("alert_resolved", It.Is<object[]>(a => ReferenceEquals(a[0], resolved)), default),
            Times.Once);
    }

    [Fact]
    public async Task BroadcastHomeAssistantGlucoseAsync_SendsGlucoseReadingToTenantHomeAssistantGroup()
    {
        var reading = new GlucoseReadingEvent { Readings = [new SensorGlucose { Mgdl = 120 }] };

        await _service.BroadcastHomeAssistantGlucoseAsync(reading);

        _mockHaClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:ha-glucose"), Times.Once);
        _mockHaClients.Verify(x => x.Group("ha-glucose"), Times.Never);
        _mockHaProxy.Verify(
            x => x.SendCoreAsync(
                "glucose_reading",
                It.Is<object[]>(args => args.Length == 1 && ReferenceEquals(args[0], reading)),
                default),
            Times.Once);
    }

    [Fact]
    public async Task BroadcastHomeAssistantGlucoseAsync_HubFailure_DoesNotThrow()
    {
        _mockHaProxy
            .Setup(x => x.SendCoreAsync("glucose_reading", It.IsAny<object[]>(), default))
            .ThrowsAsync(new Exception("home assistant hub down"));

        var act = () => _service.BroadcastHomeAssistantGlucoseAsync(
            new GlucoseReadingEvent { Readings = [new SensorGlucose { Mgdl = 120 }] });

        await act.Should().NotThrowAsync();
    }

    [Fact]
    [Parity]
    public async Task BroadcastStorageCreateAsync_ShouldSendToCollectionGroup()
    {
        // Arrange
        var collectionName = "treatments";
        var data = new { colName = "treatments", doc = new { id = "test" } };

        // Act
        await _service.BroadcastStorageCreateAsync(collectionName, data);

        // Assert
        _mockDataClients.Verify(x => x.Group($"00000000-0000-0000-0000-000000000001:{collectionName}"), Times.Once);
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync("create", It.Is<object[]>(args => args[0] == data), default),
            Times.Once
        );
    }

    [Fact]
    [Parity]
    public async Task BroadcastStorageUpdateAsync_ShouldSendToCollectionGroup()
    {
        // Arrange
        var collectionName = "entries";
        var data = new { colName = "entries", doc = new { id = "test" } };

        // Act
        await _service.BroadcastStorageUpdateAsync(collectionName, data);

        // Assert
        _mockDataClients.Verify(x => x.Group($"00000000-0000-0000-0000-000000000001:{collectionName}"), Times.Once);
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync("update", It.Is<object[]>(args => args[0] == data), default),
            Times.Once
        );
    }

    [Fact]
    [Parity]
    public async Task BroadcastStorageDeleteAsync_ShouldSendToCollectionGroup()
    {
        // Arrange
        var collectionName = "devicestatus";
        var data = new { colName = "devicestatus", doc = new { id = "test" } };

        // Act
        await _service.BroadcastStorageDeleteAsync(collectionName, data);

        // Assert
        _mockDataClients.Verify(x => x.Group($"00000000-0000-0000-0000-000000000001:{collectionName}"), Times.Once);
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync("delete", It.Is<object[]>(args => args[0] == data), default),
            Times.Once
        );
    }

    [Fact]
    [Parity]
    public async Task BroadcastNotificationAsync_ShouldSendToAlarmSubscribers()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "Test Notification",
            Message = "Test message",
            Level = 0,
        };

        // Act
        await _service.BroadcastNotificationAsync(notification);

        // Assert
        _mockAlarmClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:alarm-subscribers"), Times.Once);
        _mockAlarmGroupProxy.Verify(
            x =>
                x.SendCoreAsync(
                    "notification",
                    It.Is<object[]>(args => args[0] == notification),
                    default
                ),
            Times.Once
        );
    }

    [Fact]
    [Parity]
    public async Task BroadcastAlarmAsync_ShouldSendToAlarmSubscribers()
    {
        // Arrange
        var alarm = new NotificationBase
        {
            Title = "Test Alarm",
            Message = "Test alarm message",
            Level = 1,
        };

        // Act
        await _service.BroadcastAlarmAsync(alarm);

        // Assert
        _mockAlarmClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:alarm-subscribers"), Times.Once);
        _mockAlarmGroupProxy.Verify(
            x => x.SendCoreAsync("alarm", It.Is<object[]>(args => args[0] == alarm), default),
            Times.Once
        );
    }

    [Fact]
    [Parity]
    public async Task BroadcastUrgentAlarmAsync_ShouldSendToAlarmSubscribers()
    {
        // Arrange
        var urgentAlarm = new NotificationBase
        {
            Title = "Urgent Alarm",
            Message = "Urgent alarm message",
            Level = 2,
        };

        // Act
        await _service.BroadcastUrgentAlarmAsync(urgentAlarm);

        // Assert
        _mockAlarmClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:alarm-subscribers"), Times.Once);
        _mockAlarmGroupProxy.Verify(
            x =>
                x.SendCoreAsync(
                    "urgent_alarm",
                    It.Is<object[]>(args => args[0] == urgentAlarm),
                    default
                ),
            Times.Once
        );
    }

    [Theory]
    [InlineData(AlarmClearReach.Every, "clear_alarm")]
    [InlineData(AlarmClearReach.WebOverlay, "overlay_clear_alarm")]
    [Parity]
    public async Task BroadcastClearAlarmAsync_ShouldSendToAlarmSubscribers(AlarmClearReach reach, string eventName)
    {
        // Arrange
        var clearAlarm = new NotificationBase
        {
            Clear = true,
            Title = "Alarm Cleared",
            Message = "Alarm has been cleared",
            Group = "default",
        };

        // Act
        await _service.BroadcastClearAlarmAsync(clearAlarm, reach);

        // Assert
        _mockAlarmClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:alarm-subscribers"), Times.Once);
        _mockAlarmGroupProxy.Verify(
            x =>
                x.SendCoreAsync(
                    eventName,
                    It.Is<object[]>(args => args[0] == clearAlarm),
                    default
                ),
            Times.Once
        );
    }

    [Theory]
    [InlineData(AlarmClearReach.Every)]
    [InlineData(AlarmClearReach.WebOverlay)]
    public async Task The_web_overlay_is_cleared_from_an_all_clear_until_the_next_alarm(AlarmClearReach reach)
    {
        var tenant = SettableTenantAccessor.Resolved().TenantId;
        _overlayAlarms.Current(tenant).Cleared.Should().BeFalse("nothing is known yet");

        await _service.BroadcastAlarmAsync(new NotificationBase { Title = "High" });
        _overlayAlarms.Current(tenant).Cleared.Should().BeFalse();
        await _service.BroadcastClearAlarmAsync(new NotificationBase { Clear = true }, reach);
        _overlayAlarms.Current(tenant).Cleared.Should().BeTrue();
        _overlayAlarms.Current(Guid.NewGuid()).Cleared.Should().BeFalse("it is another tenant's");

        await _service.BroadcastUrgentAlarmAsync(new NotificationBase { Title = "Urgent low" });
        _overlayAlarms.Current(tenant).Cleared.Should().BeFalse();
        await _service.BroadcastClearAlarmAsync(new NotificationBase { Clear = true }, reach);
        await _service.BroadcastAlarmAsync(new NotificationBase { Title = "High" });
        _overlayAlarms.Current(tenant).Cleared.Should().BeFalse();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task An_alarm_sounds_on_until_the_all_clear_of_its_group_and_level(int level)
    {
        var tenant = SettableTenantAccessor.Resolved().TenantId;
        var alarm = new NotificationBase { Title = "Low", Level = level, Group = "loop" };
        await (level == 2 ? _service.BroadcastUrgentAlarmAsync(alarm) : _service.BroadcastAlarmAsync(alarm));

        await _service.BroadcastClearAlarmAsync(
            new NotificationBase { Clear = true, Level = level, Group = "default" }, AlarmClearReach.Every);
        _overlayAlarms.Current(tenant).Sounding.Should().ContainSingle().Which.RaiseId.Should().Be(alarm.RaiseId!.Value);
        await _service.BroadcastClearAlarmAsync(
            new NotificationBase { Clear = true, Level = level, Group = "loop" }, AlarmClearReach.WebOverlay);

        _overlayAlarms.Current(tenant).Sounding.Should().BeEmpty();
    }

    [Fact]
    public async Task An_alert_engine_alarm_or_all_clear_leaves_the_web_overlay_as_it_is()
    {
        var tenant = SettableTenantAccessor.Resolved().TenantId;
        await _service.BroadcastAlarmAsync(new NotificationBase { Title = "High" });

        await _service.BroadcastEngineAlarmAsync(HubEvent.EngineClearAlarm, new NotificationBase { Clear = true });
        _overlayAlarms.Current(tenant).Cleared.Should().BeFalse();

        await _service.BroadcastClearAlarmAsync(new NotificationBase { Clear = true }, AlarmClearReach.WebOverlay);
        await _service.BroadcastEngineAlarmAsync(HubEvent.EngineAlarm, new NotificationBase { Title = "Low" });
        _overlayAlarms.Current(tenant).Cleared.Should().BeTrue();
    }

    [Fact]
    public async Task A_treatment_announcement_goes_only_to_the_subscribers_that_may_read_treatments()
    {
        var announcement = new NotificationBase { Title = "Announcement", IsAnnouncement = true };

        await _service.BroadcastTreatmentAnnouncementAsync(announcement);

        _mockAlarmClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:treatment-announcements"), Times.Once);
        _mockAlarmClients.Verify(x => x.Group(It.IsAny<string>()), Times.Once);
        _mockAlarmGroupProxy.Verify(
            x => x.SendCoreAsync("treatment_announcement", It.Is<object[]>(args => args[0] == announcement), default), Times.Once);
    }

    [Fact]
    [Parity]
    public async Task BroadcastAnnouncementAsync_ShouldSendToAlarmSubscribers()
    {
        // Arrange
        var announcement = new NotificationBase
        {
            Title = "Announcement",
            Message = "Test announcement",
            IsAnnouncement = true,
        };

        // Act
        await _service.BroadcastAnnouncementAsync(announcement);

        // Assert
        _mockAlarmClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:alarm-subscribers"), Times.Once);
        _mockAlarmGroupProxy.Verify(
            x =>
                x.SendCoreAsync(
                    "announcement",
                    It.Is<object[]>(args => args[0] == announcement),
                    default
                ),
            Times.Once
        );
    }

    [Fact]
    [Parity]
    public async Task BroadcastStorageCreateAsync_WithException_ShouldLogError()
    {
        // Arrange
        _mockDataGroupProxy
            .Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), default))
            .ThrowsAsync(new Exception("Test exception"));

        var collectionName = "treatments";
        var data = new { test = "data" };

        // Act
        await _service.BroadcastStorageCreateAsync(collectionName, data);

        // Assert
        _mockLogger.Verify(
            x =>
                x.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>(
                        (v, t) => LoggedState.Text(v).Contains("Error broadcasting storage create event")
                    ),
                    It.IsAny<Exception?>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()
                ),
            Times.Once
        );
    }

    [Fact]
    public async Task BroadcastTrackerUpdateAsync_ReachesTheTenantsTrackerGroupOnly()
    {
        var instance = new TrackerInstanceDto { Id = Guid.NewGuid() };

        await _service.BroadcastTrackerUpdateAsync(TrackerRealtimeAction.Create, instance);

        _mockDataClients.Verify(
            x => x.Group("00000000-0000-0000-0000-000000000001:trackers"),
            Times.Once
        );
        _mockDataClients.Verify(x => x.Group(It.Is<string>(g => g.Contains(":user-"))), Times.Never);
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync("trackerUpdate", It.Is<object[]>(args => args.Length == 1), default),
            Times.Once
        );
    }

    [Fact]
    public async Task BroadcastSyncProgressAsync_ReachesTheSubscribersOfEveryConnector()
    {
        var progress = new SyncProgressEvent { ConnectorId = "dexcom", ConnectorName = "Dexcom", Phase = SyncPhase.Syncing, Timestamp = DateTimeOffset.UnixEpoch };

        await _service.BroadcastSyncProgressAsync(progress);

        _mockConfigClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:config:all"), Times.Once);
        _mockConfigGroupProxy.Verify(
            x => x.SendCoreAsync("syncProgress", It.Is<object[]>(args => args[0] == progress), default), Times.Once);
    }

    /// <summary><see cref="ConfigHub.Subscribe"/> names a connector's group in lower case.</summary>
    [Fact]
    public async Task BroadcastConfigChangeAsync_ReachesTheSubscribersOfTheConnectorWhateverItsCase()
    {
        await _service.BroadcastConfigChangeAsync(new ConfigurationChangeEvent { ConnectorName = "Dexcom" });

        _mockConfigClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:config:dexcom"), Times.Once);
        _mockConfigClients.Verify(x => x.Group("00000000-0000-0000-0000-000000000001:config:all"), Times.Once);
        _mockConfigGroupProxy.Verify(
            x => x.SendCoreAsync("configChanged", It.IsAny<object[]>(), default), Times.Exactly(2));
    }

    [Fact]
    public async Task BroadcastTrackerDefinitionUpdateAsync_SendsTheDefinitionIdToTheTrackerGroup()
    {
        var definitionId = Guid.NewGuid();

        await _service.BroadcastTrackerDefinitionUpdateAsync(definitionId);

        _mockDataClients.Verify(
            x => x.Group("00000000-0000-0000-0000-000000000001:trackers"),
            Times.Once
        );
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync(
                "trackerDefinitionUpdate",
                It.Is<object[]>(args => args.Length == 1
                    && (Guid)args[0].GetType().GetProperty("definitionId")!.GetValue(args[0])! == definitionId),
                default),
            Times.Once
        );
    }

    [Fact]
    public void NormalizeSubjectId_CanonicalizesCaseAndBraces()
    {
        var subject = Guid.NewGuid();

        RealtimeGroups.NormalizeSubjectId(subject.ToString().ToUpperInvariant())
            .Should().Be(subject.ToString("D"));
        RealtimeGroups.NormalizeSubjectId(subject.ToString("B"))
            .Should().Be(subject.ToString("D"));
        RealtimeGroups.NormalizeSubjectId("not-a-guid").Should().Be("not-a-guid");
    }

    [Fact]
    public async Task BroadcastNotificationCreatedAsync_RelayCopyNamesTheRecipient()
    {
        var subject = Guid.NewGuid();
        var notification = new InAppNotificationDto { Id = Guid.NewGuid() };

        await _service.BroadcastNotificationCreatedAsync(
            subject.ToString().ToUpperInvariant(),
            notification
        );

        _mockDataClients.Verify(
            x => x.Group($"00000000-0000-0000-0000-000000000001:user-{subject:D}-messages"),
            Times.Once
        );
        _mockDataClients.Verify(
            x => x.Group("00000000-0000-0000-0000-000000000001:relay"),
            Times.Once
        );
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync(
                "notificationCreated",
                It.Is<object[]>(args => args.Length == 1 && SameNotification(args[0], notification)),
                default
            ),
            Times.Once
        );
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync(
                "notificationCreated",
                It.Is<object[]>(args =>
                    args.Length == 3
                    && SameNotification(args[0], notification)
                    && (string)args[1]! == subject.ToString("D") && (string)args[2]! == NotificationReadScopes.Messages),
                default
            ),
            Times.Once
        );
    }

    [Fact]
    public async Task BroadcastNotificationArchivedAsync_RelayCopyNamesTheRecipient()
    {
        var subject = Guid.NewGuid();
        var notification = new InAppNotificationDto();
        var reason = NotificationArchiveReason.Dismissed;

        await _service.BroadcastNotificationArchivedAsync(subject.ToString(), notification, reason);

        _mockDataClients.Verify(
            x => x.Group("00000000-0000-0000-0000-000000000001:relay"),
            Times.Once
        );
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync(
                "notificationArchived",
                It.Is<object[]>(args => args.Length == 1),
                default
            ),
            Times.Once
        );
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync(
                "notificationArchived",
                It.Is<object[]>(args =>
                    args.Length == 3 && (string)args[1]! == subject.ToString("D") && (string)args[2]! == NotificationReadScopes.Messages),
                default
            ),
            Times.Once
        );
    }

    [Fact]
    public async Task BroadcastNotificationArchivedAsync_SerializesTheNotificationAndReasonUnderTheirWireNames()
    {
        var notification = new InAppNotificationDto { Id = Guid.NewGuid() };

        await _service.BroadcastNotificationArchivedAsync(
            Guid.NewGuid().ToString(),
            notification,
            NotificationArchiveReason.Expired
        );

        var payload = _mockDataGroupProxy.Invocations
            .Where(i => i.Method.Name == "SendCoreAsync" && Assert.IsType<string>(i.Arguments[0]) == "notificationArchived")
            .Select(i => Assert.IsType<object[]>(i.Arguments[1])[0])
            .First();
        var wire = JsonSerializer.SerializeToElement(
            payload,
            new JsonHubProtocolOptions().PayloadSerializerOptions
        );

        wire.EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(new[] { "notification", "archiveReason" });
        wire.GetProperty("notification").GetProperty("id").GetGuid().Should().Be(notification.Id);
        wire.GetProperty("archiveReason").GetString().Should().Be("Expired");
    }

    [Fact]
    public async Task BroadcastNotificationUpdatedAsync_RelayCopyNamesTheRecipient()
    {
        var subject = Guid.NewGuid();
        var notification = new InAppNotificationDto { Id = Guid.NewGuid() };

        await _service.BroadcastNotificationUpdatedAsync(subject.ToString(), notification);

        _mockDataClients.Verify(
            x => x.Group("00000000-0000-0000-0000-000000000001:relay"),
            Times.Once
        );
        _mockDataGroupProxy.Verify(
            x => x.SendCoreAsync(
                "notificationUpdated",
                It.Is<object[]>(args =>
                    args.Length == 3
                    && SameNotification(args[0], notification)
                    && (string)args[1]! == subject.ToString("D") && (string)args[2]! == NotificationReadScopes.Messages),
                default
            ),
            Times.Once
        );
    }

    [Fact]
    public async Task EveryNotificationPushCarriesNoActionsAndLeavesTheCallersCopy()
    {
        var subject = Guid.NewGuid().ToString();
        InAppNotificationDto WithActions() => new()
        {
            Id = Guid.NewGuid(),
            Actions = [new NotificationActionDto { ActionId = "ack", Label = "Acknowledge" }],
        };
        var created = WithActions();
        var updated = WithActions();
        var archived = WithActions();
        var mirrored = WithActions();

        await _service.BroadcastNotificationCreatedAsync(subject, created);
        await _service.BroadcastNotificationUpdatedAsync(subject, updated);
        await _service.BroadcastNotificationArchivedAsync(subject, archived, NotificationArchiveReason.Dismissed);
        await _service.BroadcastDeviceNotificationAsync(new DeviceNotificationMirror { UserId = subject, Notification = mirrored });

        var options = new JsonHubProtocolOptions().PayloadSerializerOptions;
        var wires = _mockDataGroupProxy.Invocations
            .Where(i => i.Method.Name == "SendCoreAsync")
            .Select(i => JsonSerializer.SerializeToElement(Assert.IsType<object[]>(i.Arguments[1])[0], options))
            .ToList();
        var pushes = wires
            .Select(wire => wire.TryGetProperty("notification", out var inner) ? inner : wire)
            .ToList();
        pushes.Should().HaveCount(8);
        pushes.Should().OnlyContain(wire => wire.GetProperty("actions").GetArrayLength() == 0);
        pushes.Select(wire => wire.GetProperty("id").GetGuid()).Distinct().Should()
            .BeEquivalentTo([created.Id, updated.Id, archived.Id, mirrored.Id]);
        wires.Where(wire => wire.TryGetProperty("userId", out _)).Should().HaveCount(2)
            .And.OnlyContain(wire => wire.GetProperty("userId").GetString() == subject);
        new[] { created, updated, archived, mirrored }.Should().OnlyContain(n => n.Actions.Count == 1);
    }

    private static bool SameNotification(object? sent, InAppNotificationDto notification) =>
        sent is InAppNotificationDto dto && dto.Id == notification.Id;

    private static readonly string TenantPrefix = SettableTenantAccessor.DefaultTenantId.ToString();

    private sealed class SentEvents
    {
        public List<(string Group, string Event)> Alert { get; } = [];
        public List<(string Group, string Event)> HomeAssistant { get; } = [];
    }

    private static Mock<IHubContext<THub>> RecordingHub<THub>(List<(string Group, string Event)> sent)
        where THub : Hub
    {
        var clients = new Mock<IHubClients>();
        clients
            .Setup(c => c.Group(It.IsAny<string>()))
            .Returns((string group) =>
            {
                var proxy = new Mock<IClientProxy>();
                proxy
                    .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()))
                    .Callback((string name, object[] _, CancellationToken _) => sent.Add((group, name)))
                    .Returns(Task.CompletedTask);
                return proxy.Object;
            });
        var hub = new Mock<IHubContext<THub>>();
        hub.Setup(h => h.Clients).Returns(clients.Object);
        return hub;
    }

    private (SignalRBroadcastService Service, Mock<IHubContext<HomeAssistantHub>> HaHub, SentEvents Sent) RecordingService()
    {
        var sent = new SentEvents();
        var haHub = RecordingHub<HomeAssistantHub>(sent.HomeAssistant);
        var service = new SignalRBroadcastService(
            _mockDataHubContext.Object,
            _mockAlarmHubContext.Object,
            _mockConfigHubContext.Object,
            RecordingHub<AlertHub>(sent.Alert).Object,
            haHub.Object,
            _mockOverviewHubContext.Object,
            SettableTenantAccessor.Resolved(),
            _overlayAlarms,
            Options.Create(new JsonHubProtocolOptions()),
            _mockLogger.Object
        );
        return (service, haHub, sent);
    }

    [Fact]
    public async Task BroadcastAlertResolvedAsync_SendsToAlertSubscribersAndHomeAssistantAlertsGroup()
    {
        var (service, _, sent) = RecordingService();

        await service.BroadcastAlertResolvedAsync(new AlertResolvedEvent
        {
            TenantId = SettableTenantAccessor.DefaultTenantId,
            ExcursionId = Guid.NewGuid(),
            AlertRuleId = Guid.NewGuid(),
            RuleName = "Low",
            ResolvedAt = DateTime.UtcNow,
            Reason = ExcursionCloseReason.Hysteresis,
        });

        sent.HomeAssistant.Should().Equal((TenantPrefix + ":ha-alerts", "alert_resolved"));
        sent.Alert.Should().Equal((TenantPrefix + ":alert-subscribers", "alert_resolved"));
    }

    [Fact]
    public async Task BroadcastAlertAcknowledgedAsync_SendsToAlertSubscribersAndHomeAssistantAlertsGroup()
    {
        var (service, _, sent) = RecordingService();

        await service.BroadcastAlertAcknowledgedAsync(new AlertAcknowledgedEvent
        {
            TenantId = SettableTenantAccessor.DefaultTenantId,
            ExcursionIds = [Guid.NewGuid()],
            AcknowledgedBy = "someone",
            AcknowledgedAt = DateTime.UtcNow,
        });

        sent.HomeAssistant.Should().Equal((TenantPrefix + ":ha-alerts", "alert_acknowledged"));
        sent.Alert.Should().Equal((TenantPrefix + ":alert-subscribers", "alert_acknowledged"));
    }

    [Theory]
    [InlineData(HubEvent.AlertResolved, "alert_resolved")]
    [InlineData(HubEvent.AlertAcknowledged, "alert_acknowledged")]
    [InlineData(HubEvent.AlertDispatch, "alert_dispatch")]
    [InlineData(HubEvent.AlertSnoozed, "alert_snoozed")]
    [InlineData(HubEvent.AlertTestFire, "alert_test_fire")]
    public async Task BroadcastAlertEventAsync_KeepsEventsOffHomeAssistantAlertsGroup(HubEvent hubEvent, string eventName)
    {
        var (service, _, sent) = RecordingService();

        await service.BroadcastAlertEventAsync(hubEvent, new { });

        sent.HomeAssistant.Should().BeEmpty();
        sent.Alert.Should().Equal((TenantPrefix + ":alert-subscribers", eventName));
    }

    [Fact]
    public async Task AlertDispatch_ReachesAConnectedInstanceOnceThroughItsChannel()
    {
        var (service, haHub, sent) = RecordingService();
        var connections = new HomeAssistantConnections();
        connections.Add(SettableTenantAccessor.DefaultTenantId, "ha-instance", "connection-1");
        var provider = new HomeAssistantProvider(
            haHub.Object, connections, NullLogger<HomeAssistantProvider>.Instance);
        var payload = new AlertPayload
        {
            AlertType = AlertConditionType.Threshold,
            RuleName = "Low",
            Severity = AlertRuleSeverity.Warning,
            TenantId = SettableTenantAccessor.DefaultTenantId,
            GlucoseValue = 62,
            Trend = null,
            TrendRate = null,
            ReadingTimestamp = DateTime.UtcNow,
            SubjectName = "Synthetic",
            ExcursionId = Guid.NewGuid(),
            InstanceId = Guid.NewGuid(),
            ActiveExcursionCount = 1,
        };

        await service.BroadcastAlertEventAsync(HubEvent.AlertDispatch, payload);
        await provider.SendAsync(SettableTenantAccessor.DefaultTenantId, "ha-instance", payload, CancellationToken.None);

        sent.HomeAssistant.Should().Equal((TenantPrefix + ":ha:ha-instance", "alert_dispatch"));
        sent.Alert.Should().Equal((TenantPrefix + ":alert-subscribers", "alert_dispatch"));
    }

    public enum BroadcastFailure
    {
        SendFails,
        HubUnreachable,
        NoTenant,
    }

    public static TheoryData<string, BroadcastFailure> EveryBroadcastMethod()
    {
        var data = new TheoryData<string, BroadcastFailure>();
        foreach (var method in typeof(ISignalRBroadcastService).GetMethods())
        {
            foreach (var failure in Enum.GetValues<BroadcastFailure>())
                data.Add(method.Name, failure);
        }

        return data;
    }

    /// <summary>
    /// Callers do not wrap a broadcast, so every method of the interface must swallow a failure,
    /// whether the send fails, the hub cannot hand out its clients, or the scope has no tenant, and
    /// log a failed send at error. It reflects over the interface so a method added without the
    /// isolation fails here.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryBroadcastMethod))]
    public async Task EveryBroadcastMethod_SwallowsAHubFailure(string methodName, BroadcastFailure failure)
    {
        var logger = new ListLogger<SignalRBroadcastService>();
        var (service, sends) = ServiceOverFailingHubs(failure, logger);
        var method = typeof(ISignalRBroadcastService).GetMethod(methodName)!;
        var arguments = method.GetParameters().Select(p => ArgumentFor(p.ParameterType)).ToArray();

        var act = () => (Task)method.Invoke(service, arguments)!;

        await act.Should().NotThrowAsync();
        if (failure == BroadcastFailure.SendFails)
            sends[0].Should().BeGreaterThan(0, "the method must reach a hub, or this proves nothing");
        if (failure != BroadcastFailure.NoTenant)
            logger.Entries.Any(e => e.Level == LogLevel.Error && e.Exception?.Message == "hub down")
                .Should().BeTrue("a failed broadcast is logged at error");
    }

    private static (SignalRBroadcastService Service, int[] Sends) ServiceOverFailingHubs(
        BroadcastFailure failure, ILogger<SignalRBroadcastService> logger)
    {
        var sends = new int[1];
        var proxy = new Mock<ISingleClientProxy>();
        proxy
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()))
            .Callback(() => sends[0]++)
            .ThrowsAsync(new InvalidOperationException("hub down"));

        IHubContext<THub> Hub<THub>() where THub : Hub
        {
            var clients = new Mock<IHubClients>();
            clients.Setup(c => c.Group(It.IsAny<string>())).Returns(proxy.Object);
            clients.Setup(c => c.Groups(It.IsAny<IReadOnlyList<string>>())).Returns(proxy.Object);
            clients.Setup(c => c.Client(It.IsAny<string>())).Returns(proxy.Object);

            var hub = new Mock<IHubContext<THub>>();
            if (failure == BroadcastFailure.HubUnreachable)
                hub.SetupGet(h => h.Clients).Throws(new InvalidOperationException("hub down"));
            else
                hub.SetupGet(h => h.Clients).Returns(clients.Object);
            return hub.Object;
        }

        var service = new SignalRBroadcastService(
            Hub<DataHub>(),
            Hub<AlarmHub>(),
            Hub<ConfigHub>(),
            Hub<AlertHub>(),
            Hub<HomeAssistantHub>(),
            Hub<OverviewHub>(),
            failure == BroadcastFailure.NoTenant ? new SettableTenantAccessor() : SettableTenantAccessor.Resolved(),
            new OverlayAlarmState(),
            Options.Create(new JsonHubProtocolOptions()),
            logger);
        return (service, sends);
    }

    private static object? ArgumentFor(Type type)
    {
        if (type == typeof(string)) return "value";
        if (type == typeof(object)) return new object();
        if (type == typeof(IReadOnlyCollection<string>)) return new[] { "instance" };
        if (type.IsValueType) return Activator.CreateInstance(type);
        if (type.IsAbstract) throw new NotSupportedException($"Teach ArgumentFor to build a {type}.");
        return Activator.CreateInstance(type);
    }
}
