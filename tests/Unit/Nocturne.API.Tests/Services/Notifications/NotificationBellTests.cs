using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Tests.Services.Notifications;

[Trait("Category", "Unit")]
public class NotificationBellTests
{
    /// <summary>
    /// Every type, and whether a member can take it out of their bell. A new type fails
    /// <see cref="EveryTypeIsClassifiedAndTheTemplatesAgree"/> until it is added here and its template says the same.
    /// </summary>
    private static readonly Dictionary<InAppNotificationType, AlwaysInBellReason?> Classification = new()
    {
        [InAppNotificationType.AlertFiring] = AlwaysInBellReason.AlertRuleChannel,
        [InAppNotificationType.AlertUnevaluable] = AlwaysInBellReason.Safety,
        [InAppNotificationType.AlertHeld] = AlwaysInBellReason.Safety,
        [InAppNotificationType.AlertChannelNotSending] = AlwaysInBellReason.Safety,
        [InAppNotificationType.AlertsDeviceClockAhead] = AlwaysInBellReason.Safety,
        [InAppNotificationType.GlucosePredictedLow] = AlwaysInBellReason.Safety,
        [InAppNotificationType.TeamStaffWaiting] = AlwaysInBellReason.Safety,

        [InAppNotificationType.TeamStaffJoined] = null,
        [InAppNotificationType.TeamRenamed] = null,
        [InAppNotificationType.SystemUpdateAvailable] = null,
        [InAppNotificationType.SystemReleaseInstalled] = null,
        [InAppNotificationType.SystemInstanceKeyChanged] = null,
        [InAppNotificationType.SystemInstanceKeyChangedPlatform] = null,
        [InAppNotificationType.DataRejectedUploads] = null,
        [InAppNotificationType.ProfileRawMmolValues] = null,
        [InAppNotificationType.MealMatchingSuggestedMatch] = null,
        [InAppNotificationType.GlucoseCompressionLowReview] = null,
        [InAppNotificationType.ExternalOperator] = null,
        [InAppNotificationType.ExternalApp] = null,
        [InAppNotificationType.TrackerUnconfigured] = null,
        [InAppNotificationType.TrackerAlert] = null,
        [InAppNotificationType.SystemStatisticsSummary] = null,
        [InAppNotificationType.SystemHelpResponse] = null,
        [InAppNotificationType.MembershipRequested] = null,
        [InAppNotificationType.MembershipApproved] = null,
        [InAppNotificationType.MembershipDenied] = null,
        [InAppNotificationType.SharingLinkRotated] = null,
        [InAppNotificationType.ApiKeyRotation] = null,
        [InAppNotificationType.ConnectorDeviceClockDeviation] = null,
        [InAppNotificationType.ConnectorDeclaredZoneChanged] = null,
    };

    private static readonly NotificationTemplateRegistry Templates = new NotificationTemplateRegistry().AddBuiltInTemplates();

    private static readonly Guid Member = Guid.CreateVersion7();
    private static readonly Guid OtherMember = Guid.CreateVersion7();

    private readonly InMemoryMutes _mutes = new();
    private readonly NotificationBell _bell;

    public NotificationBellTests()
    {
        _bell = new NotificationBell(_mutes, Templates);
    }

    [Fact]
    public void EveryTypeIsClassifiedAndTheTemplatesAgree()
    {
        Classification.Keys.Should().BeEquivalentTo(Enum.GetValues<InAppNotificationType>(),
            "say whether a member can take each type out of their bell");

        Classification.Where(entry => Templates.GetTemplate(entry.Key.ToWireString())?.AlwaysInBell != entry.Value)
            .Select(entry => entry.Key)
            .Should().BeEmpty("the template's AlwaysInBell is the one place the API reads");
    }

    [Fact]
    public async Task TheSettingsListEveryTypeShownUntilTheMemberTurnsItOff()
    {
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.TrackerAlert, false);

        var settings = await _bell.GetSettingsAsync(Member);

        settings.Select(s => s.Type).Should().BeEquivalentTo(Enum.GetValues<InAppNotificationType>());
        settings.Where(s => !s.ShownInBell).Select(s => s.Type).Should().Equal(InAppNotificationType.TrackerAlert);
        settings.Single(s => s.Type == InAppNotificationType.TrackerAlert).Should().BeEquivalentTo(
            new NotificationBellSetting(InAppNotificationType.TrackerAlert, NotificationCategory.Alert, null, false));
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
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.TrackerAlert, false);
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.TrackerAlert, true);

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
    }

    [Fact]
    public async Task ARecipientThatIsNotASubjectSeesEveryTypeInTheBell()
    {
        var shownInBell = await _bell.ForRecipientAsync("not-a-subject");

        shownInBell(InAppNotificationType.TrackerAlert.ToWireString()).Should().BeTrue();
    }

    [Fact]
    public async Task ATypeThatAlwaysShowsShowsEvenWithAStoredRow()
    {
        await _mutes.SetMutedAsync(Member, InAppNotificationType.GlucosePredictedLow.ToWireString(), true);

        (await _bell.ForRecipientAsync(Member.ToString()))(InAppNotificationType.GlucosePredictedLow.ToWireString())
            .Should().BeTrue();
        (await _bell.GetSettingsAsync(Member)).Single(s => s.Type == InAppNotificationType.GlucosePredictedLow)
            .ShownInBell.Should().BeTrue();
    }

    [Fact]
    public async Task TheListReadAndEveryPushCarryTheRecipientsSwitch()
    {
        var repository = new Mock<IInAppNotificationRepository>();
        var broadcast = new Mock<ISignalRBroadcastService>();
        var service = new InAppNotificationService(
            repository.Object, broadcast.Object, Templates, _bell, [], NullLogger<InAppNotificationService>.Instance);
        var user = Member.ToString();
        var muted = Stored(user, InAppNotificationType.TrackerAlert);
        var shown = Stored(user, InAppNotificationType.MembershipApproved);
        var safety = Stored(user, InAppNotificationType.GlucosePredictedLow);
        await _bell.SetShownInBellAsync(Member, InAppNotificationType.TrackerAlert, false);
        await _mutes.SetMutedAsync(Member, InAppNotificationType.GlucosePredictedLow.ToWireString(), true);
        repository.Setup(r => r.GetActiveAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync([muted, shown, safety]);
        repository.Setup(r => r.GetActiveBySourceAsync(user, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        repository.Setup(r => r.CreateAsync(It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification n, CancellationToken _) => n);
        repository.Setup(r => r.GetByIdAsync(muted.Id, It.IsAny<CancellationToken>())).ReturnsAsync(muted);
        repository.Setup(r => r.MarkAsReadAsync(muted.Id, It.IsAny<CancellationToken>())).ReturnsAsync(muted);

        var listed = await service.GetActiveNotificationsAsync(user);
        await service.CreateNotificationAsync(user, InAppNotificationType.TrackerAlert.ToWireString(), "due");
        await service.CreateNotificationAsync(user, InAppNotificationType.MembershipApproved.ToWireString(), "approved");
        await service.MarkAsReadAsync(muted.Id, user);

        listed.ToDictionary(d => d.Type, d => d.ShownInBell).Should().BeEquivalentTo(new Dictionary<string, bool>
        {
            [InAppNotificationType.TrackerAlert.ToWireString()] = false,
            [InAppNotificationType.MembershipApproved.ToWireString()] = true,
            [InAppNotificationType.GlucosePredictedLow.ToWireString()] = true,
        });
        broadcast.Verify(b => b.BroadcastNotificationCreatedAsync(user, It.Is<InAppNotificationDto>(
            d => d.Type == InAppNotificationType.TrackerAlert.ToWireString() && !d.ShownInBell)), Times.Once);
        broadcast.Verify(b => b.BroadcastNotificationCreatedAsync(user, It.Is<InAppNotificationDto>(
            d => d.Type == InAppNotificationType.MembershipApproved.ToWireString() && d.ShownInBell)), Times.Once);
        broadcast.Verify(b => b.BroadcastNotificationUpdatedAsync(user, It.Is<InAppNotificationDto>(
            d => d.Id == muted.Id && !d.ShownInBell)), Times.Once);
    }

    private static InAppNotification Stored(string userId, InAppNotificationType type) => new()
    {
        Id = Guid.CreateVersion7(),
        UserId = userId,
        Type = type.ToWireString(),
        Category = NotificationCategory.Informational,
        Title = type.ToWireString(),
    };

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
