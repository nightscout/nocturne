using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.ClientDevices;
using Npgsql;

namespace Nocturne.API.Tests.Services.Notifications;

[Trait("Category", "Unit")]
public class NotificationBellTests
{
    /// <summary>
    /// Every type, whether a member can take it out of their bell, whether a device raises it as a system
    /// notification, and whether it is mirrored to native devices. A new type fails
    /// <see cref="EveryTypeIsClassifiedAndTheTemplatesAgree"/> until it is added here and its template says the same.
    /// </summary>
    private static readonly Dictionary<InAppNotificationType, (AlwaysInBellReason? AlwaysInBell, bool RaisedOnDevice, bool MirroredToDevices)> Classification = new()
    {
        [InAppNotificationType.AlertFiring] = (AlwaysInBellReason.AlertRuleChannel, true, false),
        [InAppNotificationType.AlertUnevaluable] = (AlwaysInBellReason.Safety, true, true),
        [InAppNotificationType.AlertHeld] = (AlwaysInBellReason.Safety, true, true),
        [InAppNotificationType.AlertChannelNotSending] = (AlwaysInBellReason.Safety, false, true),
        [InAppNotificationType.AlertsDeviceClockAhead] = (AlwaysInBellReason.Safety, false, true),
        [InAppNotificationType.TeamStaffWaiting] = (AlwaysInBellReason.Safety, false, true),
        [InAppNotificationType.SystemRelayEnding] = (AlwaysInBellReason.Safety, false, true),
        [InAppNotificationType.SystemRelayOutage] = (AlwaysInBellReason.Safety, false, true),
        [InAppNotificationType.SystemFallbackFailed] = (AlwaysInBellReason.Safety, false, true),
        [InAppNotificationType.SystemDatabaseDiskLow] = (AlwaysInBellReason.Safety, false, true),
        [InAppNotificationType.SystemRelayDiscordNotLinked] = (AlwaysInBellReason.Safety, false, true),

        [InAppNotificationType.TeamStaffJoined] = (null, false, true),
        [InAppNotificationType.TeamRenamed] = (null, false, true),
        [InAppNotificationType.SystemUpdateAvailable] = (null, false, true),
        [InAppNotificationType.SystemReleaseInstalled] = (null, false, true),
        [InAppNotificationType.SystemInstanceKeyChanged] = (null, false, true),
        [InAppNotificationType.SystemInstanceKeyChangedPlatform] = (null, false, true),
        [InAppNotificationType.SystemKeyRingUnencrypted] = (null, false, true),
        [InAppNotificationType.DataRejectedUploads] = (null, false, true),
        [InAppNotificationType.ProfileRawMmolValues] = (null, false, true),
        [InAppNotificationType.MealMatchingSuggestedMatch] = (null, false, true),
        [InAppNotificationType.GlucoseCompressionLowReview] = (null, false, true),
        [InAppNotificationType.ExternalOperator] = (null, false, true),
        [InAppNotificationType.ExternalApp] = (null, false, true),
        [InAppNotificationType.MembershipRequested] = (null, false, true),
        [InAppNotificationType.MembershipApproved] = (null, false, true),
        [InAppNotificationType.MembershipDenied] = (null, false, true),
        [InAppNotificationType.SharingLinkRotated] = (null, false, true),
        [InAppNotificationType.ApiKeyRotation] = (null, false, true),
        [InAppNotificationType.ApiKeyStoredInRecords] = (null, false, true),
        [InAppNotificationType.ApiKeyRefused] = (null, false, true),
        [InAppNotificationType.ConnectorDeviceClockDeviation] = (null, false, true),
        [InAppNotificationType.ConnectorDeclaredZoneChanged] = (null, false, true),
        [InAppNotificationType.ConnectorSignInNeeded] = (null, false, true),
        [InAppNotificationType.ConnectorSourceEnding] = (null, false, true),
        [InAppNotificationType.ConnectorInsulinUnread] = (null, false, true),
        [InAppNotificationType.ConnectorFingerSticksOnly] = (null, false, true),
    };

    private static readonly NotificationTemplateRegistry Templates = new NotificationTemplateRegistry().AddBuiltInTemplates();

    private static readonly Guid Member = Guid.CreateVersion7();
    private static readonly Guid OtherMember = Guid.CreateVersion7();

    private readonly InMemoryMutes _mutes = new();
    private readonly Mock<IInAppNotificationRepository> _notifications = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly NotificationBell _bell;

    public NotificationBellTests()
    {
        _notifications.Setup(r => r.GetActiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _bell = new NotificationBell(_mutes, Templates, _notifications.Object, _broadcast.Object, NullLogger<NotificationBell>.Instance);
    }

    [Fact]
    public void EveryTypeIsClassifiedAndTheTemplatesAgree()
    {
        Classification.Keys.Should().BeEquivalentTo(Enum.GetValues<InAppNotificationType>(),
            "say whether a member can take each type out of their bell and whether a device raises it");

        Classification.Where(entry => Templates.GetTemplate(entry.Key)?.AlwaysInBell != entry.Value.AlwaysInBell)
            .Select(entry => entry.Key)
            .Should().BeEmpty("the template's AlwaysInBell is the one place the API reads");

        Classification.Where(entry => (Templates.GetTemplate(entry.Key)?.RaisedOnDevice ?? false) != entry.Value.RaisedOnDevice)
            .Select(entry => entry.Key)
            .Should().BeEmpty("the template's RaisedOnDevice is the one place the API reads");

        Classification.Where(entry => (Templates.GetTemplate(entry.Key)?.MirroredToDevices ?? true) != entry.Value.MirroredToDevices)
            .Select(entry => entry.Key)
            .Should().BeEmpty("the template's MirroredToDevices is the one place the API reads");
    }

    [Fact]
    public async Task MarkAllReadLeavesTheTypesTheBellHidesUnread()
    {
        var repository = new Mock<IInAppNotificationRepository>();
        var service = new InAppNotificationService(
            repository.Object, _broadcast.Object, Templates, _bell, DeviceText.New(), new NotificationActionHandlerTable([]), NullLogger<InAppNotificationService>.Instance);
        var user = Member.ToString();
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.MealMatchingSuggestedMatch, false);
        await _mutes.SetMutedAsync(Member, InAppNotificationType.AlertsDeviceClockAhead.ToWireString(), true);
        repository.Setup(r => r.MarkAllAsReadAsync(user, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await service.MarkAllAsReadAsync(user);

        repository.Verify(r => r.MarkAllAsReadAsync(
            user,
            It.Is<IReadOnlyCollection<string>>(types => types.Single() == InAppNotificationType.MealMatchingSuggestedMatch.ToWireString()),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheHiddenTypesAreTheOnesTurnedOffBarThoseThatAlwaysShow()
    {
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.MealMatchingSuggestedMatch, false);
        await _mutes.SetMutedAsync(Member, InAppNotificationType.AlertsDeviceClockAhead.ToWireString(), true);

        (await _bell.HiddenTypesAsync(Member.ToString())).Should().Equal(InAppNotificationType.MealMatchingSuggestedMatch.ToWireString());
        (await _bell.HiddenTypesAsync("not-a-subject")).Should().BeEmpty();
    }

    [Fact]
    public async Task TheSettingsListEveryTypeShownUntilTheMemberTurnsItOff()
    {
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.MealMatchingSuggestedMatch, false);

        var settings = await _bell.GetSettingsAsync(Member);

        settings.Select(s => s.Type).Should().BeEquivalentTo(Enum.GetValues<InAppNotificationType>());
        settings.Where(s => !s.ShownInBell).Select(s => s.Type).Should().Equal(InAppNotificationType.MealMatchingSuggestedMatch);
        settings.Single(s => s.Type == InAppNotificationType.MealMatchingSuggestedMatch).Should().BeEquivalentTo(
            new NotificationBellSetting(InAppNotificationType.MealMatchingSuggestedMatch, NotificationCategory.ActionRequired, null, false));
        settings.Single(s => s.Type == InAppNotificationType.AlertHeld).Should().BeEquivalentTo(
            new NotificationBellSetting(InAppNotificationType.AlertHeld, NotificationCategory.Alert, AlwaysInBellReason.Safety, true));
    }

    [Fact]
    public async Task AMembersSwitchIsTheirsAlone()
    {
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.MembershipApproved, false);

        (await _bell.GetSettingsAsync(OtherMember)).Should().OnlyContain(s => s.ShownInBell);
        (await _bell.ForRecipientAsync(OtherMember.ToString()))(InAppNotificationType.MembershipApproved.ToWireString())
            .Should().BeTrue();
        (await _bell.ForRecipientAsync(Member.ToString()))(InAppNotificationType.MembershipApproved.ToWireString())
            .Should().BeFalse();
    }

    [Fact]
    public async Task TurningATypeBackOnShowsItAgain()
    {
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.MealMatchingSuggestedMatch, false);
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.MealMatchingSuggestedMatch, true);

        (await _bell.GetSettingsAsync(Member)).Should().OnlyContain(s => s.ShownInBell);
        _mutes.Of(Member).Should().BeEmpty();
    }

    [Theory]
    [InlineData(InAppNotificationType.AlertFiring)]
    [InlineData(InAppNotificationType.AlertUnevaluable)]
    [InlineData(InAppNotificationType.TeamStaffWaiting)]
    public async Task ATypeThatAlwaysShowsCannotBeTurnedOff(InAppNotificationType type)
    {
        (await _bell.SetShownInBellAsync(Member, type, false)).Should().BeFalse();

        _mutes.Of(Member).Should().BeEmpty();
        _broadcast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ASwitchIsStoredWhenItsNoticesCannotBeReadToSendAgain()
    {
        _notifications.Setup(r => r.GetActiveAsync(Member.ToString(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("database unavailable"));

        (await _bell.SetShownInBellAsync(Member, InAppNotificationType.MealMatchingSuggestedMatch, false)).Should().BeTrue();

        _mutes.Of(Member).Should().BeEquivalentTo([InAppNotificationType.MealMatchingSuggestedMatch.ToWireString()]);
        _broadcast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ASavedSwitchIsSentAgainToTheMembersOwnTabsForEachActiveNoticeOfTheType()
    {
        var user = Member.ToString();
        var due = Stored(user, InAppNotificationType.MealMatchingSuggestedMatch);
        var approved = Stored(user, InAppNotificationType.MembershipApproved);
        _notifications.Setup(r => r.GetActiveAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync([due, approved]);

        await _bell.SetShownInBellAsync(Member, InAppNotificationType.MealMatchingSuggestedMatch, false);

        _broadcast.Verify(b => b.BroadcastNotificationUpdatedAsync(user, It.Is<InAppNotificationDto>(
            d => d.Id == due.Id && !d.ShownInBell)), Times.Once);
        _broadcast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnAlwaysOnNoticeIsAnnouncedWithoutReadingTheSwitches()
    {
        var bell = new NotificationBell(
            new FailingMutes(), Templates, _notifications.Object, _broadcast.Object, NullLogger<NotificationBell>.Instance);
        var repository = new Mock<IInAppNotificationRepository>();
        repository.Setup(r => r.CreateAsync(It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification n, CancellationToken _) => n);
        var service = new InAppNotificationService(
            repository.Object, _broadcast.Object, Templates, bell, DeviceText.New(), new NotificationActionHandlerTable([]), NullLogger<InAppNotificationService>.Instance);
        var user = Member.ToString();

        await service.CreateNotificationAsync(user, InAppNotificationType.AlertHeld, "held");

        _broadcast.Verify(b => b.BroadcastNotificationCreatedAsync(user, It.Is<InAppNotificationDto>(
            d => d.Type == InAppNotificationType.AlertHeld.ToWireString() && d.ShownInBell)), Times.Once);
        (await bell.ShowsAsync(user, InAppNotificationType.TeamStaffWaiting.ToWireString())).Should().BeTrue();
    }

    [Fact]
    public async Task ARecipientThatIsNotASubjectSeesEveryTypeInTheBell()
    {
        var shownInBell = await _bell.ForRecipientAsync("not-a-subject");

        shownInBell(InAppNotificationType.MealMatchingSuggestedMatch.ToWireString()).Should().BeTrue();
    }

    [Fact]
    public async Task ATypeThatAlwaysShowsShowsEvenWithAStoredRow()
    {
        await _mutes.SetMutedAsync(Member, InAppNotificationType.AlertsDeviceClockAhead.ToWireString(), true);

        (await _bell.ForRecipientAsync(Member.ToString()))(InAppNotificationType.AlertsDeviceClockAhead.ToWireString())
            .Should().BeTrue();
        (await _bell.GetSettingsAsync(Member)).Single(s => s.Type == InAppNotificationType.AlertsDeviceClockAhead)
            .ShownInBell.Should().BeTrue();
    }

    [Fact]
    public async Task TheListReadAndEveryPushCarryTheRecipientsSwitch()
    {
        var service = new InAppNotificationService(
            _notifications.Object, _broadcast.Object, Templates, _bell, DeviceText.New(), new NotificationActionHandlerTable([]), NullLogger<InAppNotificationService>.Instance);
        var user = Member.ToString();
        var muted = Stored(user, InAppNotificationType.MealMatchingSuggestedMatch);
        var shown = Stored(user, InAppNotificationType.MembershipApproved);
        var safety = Stored(user, InAppNotificationType.AlertsDeviceClockAhead);
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.MealMatchingSuggestedMatch, false);
        await _mutes.SetMutedAsync(Member, InAppNotificationType.AlertsDeviceClockAhead.ToWireString(), true);
        _notifications.Setup(r => r.GetActiveAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync([muted, shown, safety]);
        _notifications.Setup(r => r.GetActiveBySourceAsync(user, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _notifications.Setup(r => r.CreateAsync(It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification n, CancellationToken _) => n);
        _notifications.Setup(r => r.GetByIdAsync(muted.Id, It.IsAny<CancellationToken>())).ReturnsAsync(muted);
        _notifications.Setup(r => r.MarkAsReadAsync(muted.Id, It.IsAny<CancellationToken>())).ReturnsAsync(muted);
        _notifications.Setup(r => r.MarkAllAsReadAsync(user, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([shown]);

        var listed = await service.GetActiveNotificationsAsync(user);
        await service.CreateNotificationAsync(user, InAppNotificationType.MealMatchingSuggestedMatch, "due");
        await service.CreateNotificationAsync(user, InAppNotificationType.MembershipApproved, "approved");
        await service.MarkAsReadAsync(muted.Id, user);
        await service.MarkAllAsReadAsync(user);

        listed.ToDictionary(d => d.Type, d => d.ShownInBell).Should().BeEquivalentTo(new Dictionary<string, bool>
        {
            [InAppNotificationType.MealMatchingSuggestedMatch.ToWireString()] = false,
            [InAppNotificationType.MembershipApproved.ToWireString()] = true,
            [InAppNotificationType.AlertsDeviceClockAhead.ToWireString()] = true,
        });
        _broadcast.Verify(b => b.BroadcastNotificationCreatedAsync(user, It.Is<InAppNotificationDto>(
            d => d.Type == InAppNotificationType.MealMatchingSuggestedMatch.ToWireString() && !d.ShownInBell)), Times.Once);
        _broadcast.Verify(b => b.BroadcastNotificationCreatedAsync(user, It.Is<InAppNotificationDto>(
            d => d.Type == InAppNotificationType.MembershipApproved.ToWireString() && d.ShownInBell)), Times.Once);
        _broadcast.Verify(b => b.BroadcastNotificationUpdatedAsync(user, It.Is<InAppNotificationDto>(
            d => d.Id == muted.Id && !d.ShownInBell)), Times.Once);
        _broadcast.Verify(b => b.BroadcastNotificationUpdatedAsync(user, It.Is<InAppNotificationDto>(
            d => d.Id == shown.Id && d.ShownInBell)), Times.Once);
    }

    [Theory]
    [InlineData(InAppNotificationType.AlertFiring, false)]
    [InlineData(InAppNotificationType.AlertUnevaluable, true)]
    [InlineData(InAppNotificationType.AlertHeld, true)]
    public async Task ANoticeReachesNativeDevicesExactlyWhenItsTemplateMirrorsIt(InAppNotificationType type, bool mirrored)
    {
        var service = new InAppNotificationService(
            _notifications.Object, _broadcast.Object, Templates, _bell, DeviceText.New(), new NotificationActionHandlerTable([]), NullLogger<InAppNotificationService>.Instance);
        var user = Member.ToString();
        _notifications.Setup(r => r.GetActiveBySourceAsync(user, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _notifications.Setup(r => r.CreateAsync(It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification n, CancellationToken _) => n);

        await service.CreateNotificationAsync(
            user, type, "A rule name", NotificationCategory.Alert, NotificationUrgency.Urgent, source: "alerts");

        _broadcast.Verify(
            b => b.BroadcastDeviceNotificationAsync(It.Is<DeviceNotificationMirror>(m => m.Notification.Type == type.ToWireString())),
            mirrored ? Times.Once() : Times.Never());
    }

    private static InAppNotification Stored(string userId, InAppNotificationType type) => new()
    {
        Id = Guid.CreateVersion7(),
        UserId = userId,
        Type = type.ToWireString(),
        Category = NotificationCategory.Informational,
        Title = type.ToWireString(),
    };

    private sealed class FailingMutes : INotificationBellMuteRepository
    {
        public Task<IReadOnlySet<string>> GetMutedTypesAsync(Guid subjectId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The switches cannot be read.");

        public Task SetMutedAsync(Guid subjectId, string type, bool muted, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The switches cannot be written.");
    }

    private sealed class InMemoryMutes : INotificationBellMuteRepository
    {
        private readonly Dictionary<Guid, HashSet<string>> _muted = [];

        public IReadOnlySet<string> Of(Guid subjectId) => _muted.GetValueOrDefault(subjectId) ?? [];

        public Task<IReadOnlySet<string>> GetMutedTypesAsync(Guid subjectId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(Of(subjectId), StringComparer.Ordinal));

        public Task SetMutedAsync(Guid subjectId, string type, bool muted, CancellationToken cancellationToken = default)
        {
            var types = _muted.TryGetValue(subjectId, out var held) ? held : _muted[subjectId] = new HashSet<string>(StringComparer.Ordinal);
            if (muted)
                types.Add(type);
            else
                types.Remove(type);
            return Task.CompletedTask;
        }
    }
}
