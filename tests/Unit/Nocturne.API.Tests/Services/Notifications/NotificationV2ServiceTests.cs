using Nocturne.API.Services.Alerts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Devices;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Profiles;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Tests.Shared.Infrastructure;
using dotAPNS;

namespace Nocturne.API.Tests.Services.Notifications;

/// <summary>
/// Unit tests for NotificationV2Service
/// Tests the V2 notification service functionality with 1:1 legacy compatibility
/// Covers Loop notifications, generic notifications, and SignalR integration
/// </summary>
[Parity("notifications.test.js")]
public class NotificationV2ServiceTests
{
    private readonly Mock<ILogger<NotificationV2Service>> _mockLogger;
    private readonly Mock<ISignalRBroadcastService> _mockSignalRBroadcastService;
    private readonly Mock<ILoopService> _mockLoopService;
    private readonly Mock<IProfileProjectionService> _mockProfileProjection;
    private readonly NotificationV2Service _service;

    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private readonly Mock<IEngineAlarmRelay> _engineAlarms = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 3, 0, 0, TimeSpan.Zero));
    private readonly LegacyAlarmSnoozeStore _snoozes;
    private readonly HeldAlarms _heldAlarms;
    private readonly List<Guid> _tenantsSeen = [];

    public NotificationV2ServiceTests()
    {
        _snoozes = new LegacyAlarmSnoozeStore(_time);
        _engineAlarms.Setup(e => e.SoundingAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _mockLogger = new Mock<ILogger<NotificationV2Service>>();
        _mockSignalRBroadcastService = new Mock<ISignalRBroadcastService>();
        _heldAlarms = new HeldAlarms(
            _snoozes,
            new ServiceCollection()
                .AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor(onSet: t => _tenantsSeen.Add(t.TenantId)))
                .AddScoped(_ => _mockSignalRBroadcastService.Object)
                .BuildServiceProvider()
                .GetRequiredService<IServiceScopeFactory>(),
            _time,
            Mock.Of<ILogger<HeldAlarms>>());
        _mockLoopService = new Mock<ILoopService>();
        _mockProfileProjection = new Mock<IProfileProjectionService>();

        _service = new NotificationV2Service(
            _mockLogger.Object,
            _mockSignalRBroadcastService.Object,
            _mockProfileProjection.Object,
            _mockLoopService.Object,
            _engineAlarms.Object,
            SettableTenantAccessor.Resolved(Tenant),
            _heldAlarms,
            _time
        );
    }

    private (NotificationV2Service Service, MockApnsClientFactory Apns) CreateWithLoopPush(
        Profile? currentProfile,
        string? pushServerEnvironment = null
    )
    {
        var apns = new MockApnsClientFactory();
        var loopService = new LoopService(
            Mock.Of<ILogger<LoopService>>(),
            Options.Create(
                new LoopConfiguration
                {
                    ApnsKey = "mock-key",
                    ApnsKeyId = "ABC123DEFG",
                    DeveloperTeamId = "TEAM123456",
                    PushServerEnvironment = pushServerEnvironment ?? new LoopConfiguration().PushServerEnvironment,
                }
            ),
            apns,
            new SettableTenantAccessor(), FixedOnlySite.Yes, TimeProvider.System
        );
        _mockProfileProjection
            .Setup(p => p.GetCurrentProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(currentProfile);

        var service = new NotificationV2Service(
            _mockLogger.Object,
            _mockSignalRBroadcastService.Object,
            _mockProfileProjection.Object,
            loopService,
            _engineAlarms.Object,
            SettableTenantAccessor.Resolved(Tenant),
            _heldAlarms,
            _time
        );
        return (service, apns);
    }

    private static Profile ProfileWithLoopSettings(
        string? deviceToken,
        string? bundleIdentifier,
        bool? isApnsProduction = null
    ) =>
        new()
        {
            IsAPNSProduction = isApnsProduction,
            LoopSettings = new LoopProfileSettings
            {
                DeviceToken = deviceToken,
                BundleIdentifier = bundleIdentifier,
            },
        };

    #region Silenced alarms

    private Task<NotificationV2Response> RaiseAsync(int level, string? group = "default", bool announcement = false, bool clear = false, string title = "Alarm") =>
        _service.ProcessNotificationAsync(new NotificationBase
        {
            Title = title,
            Level = level,
            Group = group!,
            IsAnnouncement = announcement,
            Clear = clear,
        });

    /// <summary>An ack whose all-clear takes a while to go out.</summary>
    private Task AckAsync(int level, string group = "default")
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast
            .Setup(b => b.BroadcastClearAlarmAsync(It.IsAny<NotificationBase>(), It.IsAny<AlarmClearReach>()))
            .Returns(Task.CompletedTask)
            .Callback(() => _time.Advance(_clearTakes));
        return new NotificationV1Service(
                Mock.Of<ILogger<NotificationV1Service>>(), Mock.Of<Nocturne.Core.Contracts.Identity.IAuthorizationService>(),
                broadcast.Object, SettableTenantAccessor.Resolved(Tenant), _snoozes,
                new LegacyNotificationStore(_time), Mock.Of<IDocumentProcessingService>(), _time)
            .AckNotificationAsync(new NotificationAckRequest
            {
                Level = level,
                Group = group,
                Time = 30 * 60 * 1000,
                Clear = AlarmClearReach.Every,
            });
    }

    private TimeSpan _clearTakes = TimeSpan.Zero;

    private int Alarms() => _mockSignalRBroadcastService.Invocations.Count(i =>
        i.Method.Name is nameof(ISignalRBroadcastService.BroadcastAlarmAsync) or nameof(ISignalRBroadcastService.BroadcastUrgentAlarmAsync));

    private NotificationBase[] Sent() => [.. _mockSignalRBroadcastService.Invocations.ToArray()
        .Where(i => i.Method.Name is nameof(ISignalRBroadcastService.BroadcastAlarmAsync) or nameof(ISignalRBroadcastService.BroadcastUrgentAlarmAsync))
        .Select(i => (NotificationBase)i.Arguments[0]!)];

    private async Task<NotificationBase[]> SentAsync(int count)
    {
        await Eventually.UntilAsync($"{count} alarms to be sent", () => Sent().Length >= count);
        return Sent();
    }

    [Fact]
    public async Task The_id_of_a_raise_is_not_taken_from_the_caller()
    {
        var announcement = new NotificationBase { Title = "Lunch", IsAnnouncement = true, RaiseId = Guid.NewGuid() };

        await _service.ProcessNotificationAsync(announcement);

        _mockSignalRBroadcastService.Verify(b => b.BroadcastAnnouncementAsync(It.Is<NotificationBase>(n => n.RaiseId == null)), Times.Once);
    }

    [Theory]
    [InlineData(1, nameof(ISignalRBroadcastService.BroadcastAlarmAsync))]
    [InlineData(2, nameof(ISignalRBroadcastService.BroadcastUrgentAlarmAsync))]
    public async Task The_newest_alarm_of_an_acked_level_and_group_is_sent_once_when_the_silence_ends(int level, string sentAs)
    {
        await AckAsync(level);
        _time.Advance(TimeSpan.FromMinutes(10));
        await RaiseAsync(level, title: "older");
        _time.Advance(TimeSpan.FromMinutes(5));

        var held = await RaiseAsync(level, title: "newer");

        held.Success.Should().BeTrue();
        held.Message.Should().Contain("held");
        System.Text.Json.JsonSerializer.Serialize(held.Data).Should().Contain("\"silenced_until\":\"2026-12-24T03:30:00");
        _time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        _mockSignalRBroadcastService.Invocations.Should().BeEmpty();

        _time.Advance(TimeSpan.FromSeconds(1));

        (await SentAsync(1)).Should().ContainSingle().Which.Title.Should().Be("newer");
        _mockSignalRBroadcastService.Invocations.Single().Method.Name.Should().Be(sentAs);
        _tenantsSeen.Should().Equal(Tenant);
    }

    [Theory]
    [InlineData(0, "default", 0)]
    [InlineData(1, "default", 1)]
    [InlineData(2, "default", 0)]
    [InlineData(0, "pump", 1)]
    public async Task An_all_clear_drops_what_is_held_of_its_group_at_its_level_and_below(int level, string group, int sent)
    {
        await AckAsync(2);
        await RaiseAsync(1);
        await RaiseAsync(2);

        await RaiseAsync(level, group, clear: true);
        _time.Advance(TimeSpan.FromMinutes(30));

        if (sent == 0)
            (await Eventually.HoldsWithinAsync(() => Sent().Length > 0, TimeSpan.FromSeconds(1))).Should().BeFalse();
        else
            (await SentAsync(sent)).Should().HaveCount(sent);
    }

    [Fact]
    public async Task Only_the_urgent_one_of_a_group_is_sent_when_both_levels_are_due()
    {
        _clearTakes = TimeSpan.FromSeconds(2);
        await AckAsync(2);
        await RaiseAsync(1, title: "warning");
        await RaiseAsync(2, title: "urgent");
        _time.Advance(TimeSpan.FromMinutes(30) - _clearTakes);

        await SentAsync(1);
        _time.Advance(_clearTakes);
        await Task.Delay(50);

        (await SentAsync(1)).Select(n => n.Title).Should().Equal("urgent");
    }

    [Fact]
    public async Task A_warning_does_not_wait_for_an_urgent_one_that_is_silenced_longer()
    {
        _snoozes.TrySnooze(Tenant, 1, "default", 60_000);
        _snoozes.TrySnooze(Tenant, 2, "default", 600_000);
        await RaiseAsync(1, title: "warning");
        await RaiseAsync(2, title: "urgent");

        _time.Advance(TimeSpan.FromMinutes(1));

        (await SentAsync(1)).Select(n => n.Title).Should().Equal("warning");
    }

    [Fact]
    public async Task An_alarm_raised_again_after_an_all_clear_is_sent_once()
    {
        await AckAsync(2);
        for (var i = 0; i < 3; i++)
        {
            await RaiseAsync(2);
            await RaiseAsync(0, clear: true);
        }
        await RaiseAsync(2, title: "last");
        _time.Advance(TimeSpan.FromMinutes(30));

        await SentAsync(1);
        await Task.Delay(50);

        (await SentAsync(1)).Select(n => n.Title).Should().Equal("last");
    }

    [Fact]
    public async Task An_alarm_raised_after_the_silence_goes_out_at_once_and_replaces_one_still_held()
    {
        _snoozes.TrySnooze(Tenant, 2, "default", 60_000);
        await RaiseAsync(2, title: "held");
        _time.Advance(TimeSpan.FromMinutes(1));
        await SentAsync(1);

        await RaiseAsync(2, title: "new");

        (await SentAsync(2)).Select(n => n.Title).Should().Equal("held", "new");
    }

    [Theory]
    [InlineData(2, "default", 1, "default", true)]
    [InlineData(1, "default", 2, "default", false)]
    [InlineData(2, "default", 2, "pump", false)]
    [InlineData(2, "default", 2, null, true)]
    [InlineData(2, "default", 2, "", true)]
    public async Task An_ack_holds_back_its_group_at_its_level_and_below(
        int ackLevel, string ackGroup, int level, string? group, bool held)
    {
        await AckAsync(ackLevel, ackGroup);

        await RaiseAsync(level, group);

        Alarms().Should().Be(held ? 0 : 1);
    }

    [Fact]
    public async Task An_announcement_an_all_clear_and_an_info_pass_a_silence()
    {
        await AckAsync(2);
        _snoozes.TrySnooze(Tenant, 0, "default", 60_000);

        await RaiseAsync(2, announcement: true);
        await RaiseAsync(2, clear: true);
        await RaiseAsync(0);

        _mockSignalRBroadcastService.Invocations.Select(i => i.Method.Name).Should().Equal(
            nameof(ISignalRBroadcastService.BroadcastAnnouncementAsync),
            nameof(ISignalRBroadcastService.BroadcastClearAlarmAsync),
            nameof(ISignalRBroadcastService.BroadcastNotificationAsync));
    }

    [Fact]
    public async Task An_ack_of_another_tenant_holds_nothing_back()
    {
        _snoozes.TrySnooze(Guid.NewGuid(), 2, "default", 60_000);

        await RaiseAsync(2);

        Alarms().Should().Be(1);
    }

    #endregion

    #region SendLoopNotificationAsync Tests

    [Fact]
    public async Task SendLoopNotificationAsync_RemoteCarbs_PushesToTheProfilesDevice()
    {
        var (service, apns) = CreateWithLoopPush(
            ProfileWithLoopSettings("profile-device-token", "com.loopkit.Loop")
        );

        var result = await service.SendLoopNotificationAsync(
            new LoopNotificationData
            {
                EventType = "Remote Carbs Entry",
                RemoteCarbs = "20.0",
                RemoteAbsorption = "3.0",
                Otp = "123456",
                EnteredBy = "caregiver",
                CreatedAt = "2026-09-30T01:02:03.000Z",
            },
            "10.0.0.5"
        );

        result.Success.Should().BeTrue(result.Message);
        var push = apns.CapturedPushes.Should().ContainSingle().Subject;
        push.DeviceToken.Should().Be("profile-device-token");
        push.BundleId.Should().Be("com.loopkit.Loop");
        push.SentToDevelopmentServer.Should().BeFalse();
        push.GetProperty("carbs-entry").Should().Be("20");
        push.GetProperty("absorption-time").Should().Be("3");
        push.GetProperty("otp").Should().Be("123456");
        push.GetProperty("start-time").Should().Be("2026-09-30T01:02:03.000Z");
        push.GetProperty("remote-address").Should().Be("10.0.0.5");
    }

    [Theory]
    [InlineData(false, "production", true)]
    [InlineData(true, "development", false)]
    [InlineData(null, "production", false)]
    [InlineData(null, "development", true)]
    public async Task SendLoopNotificationAsync_TheProfilesEnvironmentOutranksTheConfiguredOne(
        bool? profileIsProduction,
        string configuredEnvironment,
        bool expectDevelopmentServer
    )
    {
        var (service, apns) = CreateWithLoopPush(
            ProfileWithLoopSettings("profile-device-token", "com.loopkit.Loop", profileIsProduction),
            configuredEnvironment
        );

        var result = await service.SendLoopNotificationAsync(
            new LoopNotificationData { EventType = "Temporary Override Cancel" },
            "10.0.0.5"
        );

        result.Success.Should().BeTrue(result.Message);
        apns.CapturedPushes.Should().ContainSingle().Which
            .SentToDevelopmentServer.Should().Be(expectDevelopmentServer);
    }

    [Fact]
    public async Task SendLoopNotificationAsync_NoProfile_FailsWithoutPushing()
    {
        var (service, apns) = CreateWithLoopPush(currentProfile: null);

        var result = await service.SendLoopNotificationAsync(
            new LoopNotificationData { EventType = "Temporary Override Cancel" },
            "10.0.0.5"
        );

        result.Success.Should().BeFalse();
        result.Message.Should().Be("Loop notification failed: Could not find loopSettings in profile.");
        apns.CapturedPushes.Should().BeEmpty();
    }

    [Fact]
    public async Task SendLoopNotificationAsync_ProfileWithoutDeviceToken_FailsWithoutPushing()
    {
        var (service, apns) = CreateWithLoopPush(ProfileWithLoopSettings(null, "com.loopkit.Loop"));

        var result = await service.SendLoopNotificationAsync(
            new LoopNotificationData { EventType = "Temporary Override Cancel" },
            "10.0.0.5"
        );

        result.Success.Should().BeFalse();
        result.Message.Should().Be("Loop notification failed: Could not find deviceToken in loopSettings.");
        apns.CapturedPushes.Should().BeEmpty();
    }

    [Fact]
    public async Task SendLoopNotificationAsync_ApnsRejectsThePush_Fails()
    {
        var (service, apns) = CreateWithLoopPush(
            ProfileWithLoopSettings("profile-device-token", "com.loopkit.Loop")
        );
        apns.NextResponse = ApnsResponse.Error(ApnsResponseReason.BadDeviceToken, "BadDeviceToken");

        var result = await service.SendLoopNotificationAsync(
            new LoopNotificationData { EventType = "Remote Bolus Entry", RemoteBolus = "1.5", Otp = "123456" },
            "10.0.0.5"
        );

        result.Success.Should().BeFalse();
        result.Message.Should().StartWith("APNs delivery failed:");
    }

    #endregion


    #region ProcessNotificationAsync Tests

    [Fact]
    public async Task ProcessNotificationAsync_StampsTheResponseFromTheClock()
    {
        var now = new DateTimeOffset(2026, 10, 29, 3, 4, 5, TimeSpan.Zero);
        var service = new NotificationV2Service(
            _mockLogger.Object,
            _mockSignalRBroadcastService.Object,
            _mockProfileProjection.Object,
            _mockLoopService.Object,
            _engineAlarms.Object,
            SettableTenantAccessor.Resolved(Tenant),
            _heldAlarms,
            new FakeTimeProvider(now)
        );

        var result = await service.ProcessNotificationAsync(new NotificationBase { Title = "Test", Level = 0 });

        result.Timestamp.Should().Be(now.ToUnixTimeMilliseconds());
        result.Data.Should().BeEquivalentTo(new
        {
            title = "Test",
            group = "default",
            level = 0,
            processed_at = "2026-10-29T03:04:05.0000000+00:00",
        });
    }

    [Fact]
    public async Task ProcessNotificationAsync_WithValidNotification_ReturnsSuccess()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "Test Notification",
            Message = "This is a test notification",
            Level = 0, // INFO
            Group = "test-group",
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Plugin = "test-plugin",
            IsAnnouncement = false,
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();
        result.Message.Should().Be("Notification processed successfully");
        result.Data.Should().NotBeNull();
        result.Timestamp.Should().BeGreaterThan(0);

        // Verify SignalR broadcast was called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastNotificationAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );
    }

    [Fact]
    public async Task ProcessNotificationAsync_WithOnlyTitle_ReturnsSuccess()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "Title Only Notification",
            Message = "", // Empty message
            Level = 0,
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();
        result.Message.Should().Be("Notification processed successfully");

        // Verify SignalR broadcast was called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastNotificationAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );
    }

    [Fact]
    public async Task ProcessNotificationAsync_WithOnlyMessage_ReturnsSuccess()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "", // Empty title
            Message = "Message Only Notification",
            Level = 0,
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();
        result.Message.Should().Be("Notification processed successfully");

        // Verify SignalR broadcast was called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastNotificationAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );
    }

    [Fact]
    public async Task ProcessNotificationAsync_WithNoTitleAndNoMessage_ReturnsFailure()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "", // Empty title
            Message = "", // Empty message
            Level = 0,
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeFalse();
        result.Message.Should().Be("Notification must have either title or message");
        result.Timestamp.Should().BeGreaterThan(0);
        result.Data.Should().BeNull();

        // Verify SignalR broadcast was NOT called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastNotificationAsync(It.IsAny<NotificationBase>()),
            Times.Never
        );
    }

    [Fact]
    public async Task ProcessNotificationAsync_WithNullTitleAndMessage_ReturnsFailure()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = null!, // Null title
            Message = null!, // Null message
            Level = 0,
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeFalse();
        result.Message.Should().Be("Notification must have either title or message");
        result.Timestamp.Should().BeGreaterThan(0);
        result.Data.Should().BeNull();
    }

    [Fact]
    public async Task ProcessNotificationAsync_WithWarnLevel_CallsAlarmBroadcast()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "Warning Notification",
            Message = "This is a warning",
            Level = 1, // WARN
            Group = "alarms",
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();

        // Verify correct SignalR broadcast method was called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastAlarmAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );

        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastNotificationAsync(It.IsAny<NotificationBase>()),
            Times.Never
        );
    }

    [Fact]
    public async Task ProcessNotificationAsync_WithUrgentLevel_CallsUrgentAlarmBroadcast()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "Urgent Notification",
            Message = "This is urgent",
            Level = 2, // URGENT
            Group = "critical",
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();

        // Verify correct SignalR broadcast method was called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastUrgentAlarmAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );

        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastAlarmAsync(It.IsAny<NotificationBase>()),
            Times.Never
        );

        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastNotificationAsync(It.IsAny<NotificationBase>()),
            Times.Never
        );
    }

    [Fact]
    public async Task ProcessNotificationAsync_WithAnnouncement_CallsAnnouncementBroadcast()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "System Announcement",
            Message = "System maintenance scheduled",
            Level = 0,
            IsAnnouncement = true,
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();

        // Verify correct SignalR broadcast method was called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastAnnouncementAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );

        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastNotificationAsync(It.IsAny<NotificationBase>()),
            Times.Never
        );
    }

    [Theory]
    [InlineData(false, AlarmClearReach.Every)]
    [InlineData(true, AlarmClearReach.WebOverlay)]
    public async Task ProcessNotificationAsync_WithClearAlarm_DismissesNoSoundingEngineAlarm(bool sounding, AlarmClearReach reach)
    {
        _engineAlarms.Setup(e => e.SoundingAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(sounding ? [new SoundingAlarm(Guid.NewGuid(), 2)] : []);

        await _service.ProcessNotificationAsync(new NotificationBase { Title = "Clear", Message = "Cleared", Clear = true });

        _mockSignalRBroadcastService.Verify(x => x.BroadcastClearAlarmAsync(It.IsAny<NotificationBase>(), reach), Times.Once);
    }

    [Fact]
    public async Task ProcessNotificationAsync_WithClearAlarm_CallsClearAlarmBroadcast()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "Clear Alarm",
            Message = "Alarm condition cleared",
            Level = 1,
            Clear = true,
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();

        // Verify correct SignalR broadcast method was called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastClearAlarmAsync(It.IsAny<NotificationBase>(), It.IsAny<AlarmClearReach>()),
            Times.Once
        );

        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastAlarmAsync(It.IsAny<NotificationBase>()),
            Times.Never
        );
    }

    [Fact]
    public async Task ProcessNotificationAsync_AppliesDefaults()
    {
        // Arrange
        var notification = new NotificationBase
        {
            Title = "", // Will default to "Notification"
            Message = "Test message",
            Group = "", // Will default to "default"
            Timestamp = 0, // Will default to current time
            Level = 0,
        };

        // Act
        var result = await _service.ProcessNotificationAsync(notification);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();

        // Verify defaults were applied through successful processing
        result.Data.Should().NotBeNull();
    }

    #endregion

    #region GetNotificationStatusAsync Tests

    [Fact]
    public async Task GetNotificationStatusAsync_WithValidLoopService_ReturnsCompleteStatus()
    {
        // Arrange
        _mockLoopService.Setup(x => x.IsConfigurationValidAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        // Act
        var result = await _service.GetNotificationStatusAsync();

        // Assert
        result.Should().NotBeNull();

        // Method completes successfully, result is a structured object
        // (Cannot test dynamic properties easily in unit tests)
    }

    [Fact]
    public async Task GetNotificationStatusAsync_WithInvalidLoopService_ReturnsLimitedStatus()
    {
        // Arrange
        _mockLoopService.Setup(x => x.IsConfigurationValidAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        // Act
        var result = await _service.GetNotificationStatusAsync();

        // Assert
        result.Should().NotBeNull();

        // Method should complete successfully even with invalid Loop service
    }

    #endregion

    #region Integration and Edge Case Tests

    [Fact]
    public async Task NotificationV2Service_HandlesMultipleNotificationLevels()
    {
        // Arrange
        var infoNotification = new NotificationBase
        {
            Title = "Info",
            Message = "Info",
            Level = 0,
        };
        var warnNotification = new NotificationBase
        {
            Title = "Warn",
            Message = "Warn",
            Level = 1,
        };
        var urgentNotification = new NotificationBase
        {
            Title = "Urgent",
            Message = "Urgent",
            Level = 2,
        };

        // Act
        var infoResult = await _service.ProcessNotificationAsync(infoNotification);
        var warnResult = await _service.ProcessNotificationAsync(warnNotification);
        var urgentResult = await _service.ProcessNotificationAsync(urgentNotification);

        // Assert
        infoResult.Success.Should().BeTrue();
        warnResult.Success.Should().BeTrue();
        urgentResult.Success.Should().BeTrue();

        // Verify different broadcast methods were called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastNotificationAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastAlarmAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastUrgentAlarmAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );
    }

    [Fact]
    public async Task NotificationV2Service_HandlesSpecialNotificationTypes()
    {
        // Arrange
        var clearNotification = new NotificationBase
        {
            Title = "Clear",
            Message = "Clear",
            Level = 1,
            Clear = true,
        };
        var announcementNotification = new NotificationBase
        {
            Title = "Announcement",
            Message = "Announcement",
            Level = 0,
            IsAnnouncement = true,
        };

        // Act
        var clearResult = await _service.ProcessNotificationAsync(clearNotification);
        var announcementResult = await _service.ProcessNotificationAsync(announcementNotification);

        // Assert
        clearResult.Success.Should().BeTrue();
        announcementResult.Success.Should().BeTrue();

        // Verify special broadcast methods were called
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastClearAlarmAsync(It.IsAny<NotificationBase>(), It.IsAny<AlarmClearReach>()),
            Times.Once
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastAnnouncementAsync(It.IsAny<NotificationBase>()),
            Times.Once
        );
    }

    #endregion
}
