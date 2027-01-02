using Nocturne.Core.Models.ClientDevices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.NotificationActionHandlers;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Services.Notifications;

/// <summary>
/// Unit tests for the per-subject bookkeeping on <see cref="InAppNotificationService"/>: the
/// single mark-read ownership/no-op guards, bulk mark-all-read broadcasting, the archive
/// ownership guard that confines <c>DELETE /api/v4/notifications/{id}</c> to the caller's own rows,
/// the action dispatcher, and the per-source active cap that supersedes a source's oldest notifications.
/// </summary>
public class InAppNotificationServiceTests
{
    private readonly Mock<IInAppNotificationRepository> _repository = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly Mock<INotificationBell> _bell = new();
    private readonly InAppNotificationService _service;

    public InAppNotificationServiceTests()
    {
        _repository
            .Setup(r => r.FindBySourceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _bell.Setup(b => b.ForRecipientAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<Func<string, bool>>(_ => true));
        _bell.Setup(b => b.HiddenTypesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());
        _bell.Setup(b => b.ShowsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _service = new InAppNotificationService(
            _repository.Object,
            _broadcast.Object,
            Mock.Of<INotificationTemplateRegistry>(),
            _bell.Object,
            DeviceText.New(),
            new NotificationActionHandlerTable([]),
            Mock.Of<ILogger<InAppNotificationService>>()
        );
    }

    private const string Source = "meal_matching";

    [Theory]
    [InlineData(InAppNotificationType.MembershipRequested)]
    [InlineData(InAppNotificationType.AlertChannelNotSending)]
    public async Task CreateNotificationAsync_ForATypeThatNamesAPerson_IsRefusedBeforeAnySideEffect(InAppNotificationType type)
    {
        var act = () => _service.CreateNotificationAsync(
            "user-1", type, "title", NotificationCategory.Alert, source: Source, cancellationToken: CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;

        thrown.Message.Should().NotContain("UnlessActive").And.NotContain("Async");
        _repository.VerifyNoOtherCalls();
        _broadcast.VerifyNoOtherCalls();
    }

    public static TheoryData<InAppNotificationType> EveryType => [.. Enum.GetValues<InAppNotificationType>()];

    [Theory]
    [MemberData(nameof(EveryType))]
    public async Task ANoticeIsStoredAndServedUnderItsWireName(InAppNotificationType type)
    {
        InAppNotification? stored = null;
        _repository
            .Setup(r => r.CreateAsync(It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .Callback((InAppNotification n, CancellationToken _) => stored = n)
            .ReturnsAsync((InAppNotification n, CancellationToken _) => n);
        _repository
            .Setup(r => r.CreateUnlessActiveAsync(It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .Callback((InAppNotification n, CancellationToken _) => stored = n)
            .ReturnsAsync((InAppNotification n, CancellationToken _) => n);
        InAppNotificationDto? served = null;
        _broadcast
            .Setup(b => b.BroadcastNotificationCreatedAsync(It.IsAny<string>(), It.IsAny<InAppNotificationDto>()))
            .Callback((string _, InAppNotificationDto dto) => served = dto)
            .Returns(Task.CompletedTask);

        if (NotificationSubjectNaming.Pointers.ContainsKey(type.ToWireString()))
            await _service.CreateNotificationUnlessActiveAsync("user-1", type, "title", "source-1", NotificationCategory.Informational);
        else
            await _service.CreateNotificationAsync("user-1", type, "title", NotificationCategory.Informational);

        var wire = EnumWireNames<InAppNotificationType>.Of(type);
        stored!.Type.Should().Be(wire);
        served!.Type.Should().Be(wire);
        _repository.Verify(
            r => r.FindBySourceAsync(It.IsAny<string>(), It.Is<string>(t => t != wire), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>The tray gets the label to translate; the desktop app, which has no translations, gets words.</summary>
    [Fact]
    public async Task ALabelWithValuesReachesTheTrayAsAKeyAndADeviceInWords()
    {
        _repository
            .Setup(r => r.CreateUnlessActiveAsync(It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification n, CancellationToken _) => n);

        await _service.CreateNotificationUnlessActiveAsync(
            "user-1", InAppNotificationType.MembershipRequested, NotificationLabel.MembershipRequested.ToWireString(), "request-1",
            NotificationCategory.ActionRequired,
            metadata: new Dictionary<string, object> { [NotificationParameters.RequesterName] = "Ada" });

        _broadcast.Verify(b => b.BroadcastNotificationCreatedAsync(
            "user-1", It.Is<InAppNotificationDto>(n => n.Title == "membership_requested")), Times.Once);
        _broadcast.Verify(b => b.BroadcastDeviceNotificationAsync(
            It.Is<DeviceNotificationMirror>(m => m.UserId == "user-1" && m.Notification.Title == "Membership request from Ada")), Times.Once);
    }

    /// <summary>
    /// Files <paramref name="notice"/> with the template of its type and returns what its device is sent,
    /// or null when it is sent nothing.
    /// </summary>
    private async Task<InAppNotificationDto?> MirrorOfAsync(DeviceNotice notice)
    {
        _repository
            .Setup(r => r.CreateAsync(It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification n, CancellationToken _) => n);
        _repository
            .Setup(r => r.CreateUnlessActiveAsync(It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification n, CancellationToken _) => n);
        _repository
            .Setup(r => r.GetActiveBySourceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        InAppNotificationDto? mirrored = null;
        _broadcast
            .Setup(b => b.BroadcastDeviceNotificationAsync(It.IsAny<DeviceNotificationMirror>()))
            .Callback((DeviceNotificationMirror m) => mirrored = m.Notification)
            .Returns(Task.CompletedTask);
        var service = new InAppNotificationService(
            _repository.Object,
            _broadcast.Object,
            new NotificationTemplateRegistry().AddBuiltInTemplates(),
            _bell.Object,
            DeviceText.New(),
            new NotificationActionHandlerTable([]),
            Mock.Of<ILogger<InAppNotificationService>>());

        if (NotificationSubjectNaming.NamesSomeone(notice.Type))
            await service.CreateNotificationUnlessActiveAsync(
                "user-1", notice.Type, notice.Title, "source-1", subtitle: notice.Subtitle, metadata: notice.StoredMetadata);
        else
            await service.CreateNotificationAsync(
                "user-1", notice.Type, notice.Title, subtitle: notice.Subtitle, metadata: notice.StoredMetadata);

        return mirrored;
    }

    [Theory]
    [MemberData(nameof(DeviceNotices.All), MemberType = typeof(DeviceNotices))]
    public async Task AnImportantNoticeReachesADeviceInWordsAndTheTrayAsItIsStored(DeviceNotice notice)
    {
        var mirrored = await MirrorOfAsync(notice);

        mirrored.Should().NotBeNull();
        (mirrored!.Title, mirrored.Subtitle).Should().Be((notice.WordedTitle, notice.WordedBody));
        _broadcast.Verify(b => b.BroadcastNotificationCreatedAsync(
            "user-1", It.Is<InAppNotificationDto>(n => n.Title == notice.Title && n.Subtitle == notice.Subtitle)), Times.Once);
    }

    /// <summary>"review" is a label and "low" has the shape of one; here a person wrote them.</summary>
    [Theory]
    [InlineData(InAppNotificationType.AlertUnevaluable, "low", "alert_unevaluable_subtitle", "low", "This rule cannot run as set, so it sends no alerts. Open Nocturne.")]
    [InlineData(InAppNotificationType.AlertUnevaluable, "review", "alert_unevaluable_subtitle", "review", "This rule cannot run as set, so it sends no alerts. Open Nocturne.")]
    [InlineData(InAppNotificationType.AlertHeld, "review", "alert_held_subtitle", "review", "This rule has waited 24 hours for usable data, so it cannot send alerts until usable data comes back. Open Nocturne.")]
    [InlineData(InAppNotificationType.MembershipRequested, "membership_requested", "please", "You have a membership request", "please")]
    [InlineData(InAppNotificationType.MembershipRequested, "membership_requested", "review", "You have a membership request", "review")]
    public async Task ANoticeInAPersonsWordsReachesADeviceWhateverTheyWrote(
        InAppNotificationType type, string title, string subtitle, string wordedTitle, string wordedBody)
    {
        var mirrored = await MirrorOfAsync(new DeviceNotice(type, title, subtitle, wordedTitle, wordedBody));

        mirrored.Should().NotBeNull();
        (mirrored!.Title, mirrored.Subtitle).Should().Be((wordedTitle, wordedBody));
    }

    [Theory]
    [InlineData(InAppNotificationType.TeamStaffWaiting)]
    [InlineData(InAppNotificationType.SystemUpdateAvailable)]
    [InlineData(InAppNotificationType.AlertFiring)]
    public async Task ANoticeThatIsInformationalOrSentAnotherWayStaysOffTheDeviceEvenInWords(InAppNotificationType type) =>
        (await MirrorOfAsync(new DeviceNotice(type, "Words", "More words", "", ""))).Should().BeNull();

    private static InAppNotification Notification(
        string userId,
        DateTime? readAt = null,
        string? source = null,
        DateTime createdAt = default
    ) => new()
    {
        Id = Guid.CreateVersion7(),
        UserId = userId,
        Type = "glucose.compression_low_review",
        Category = NotificationCategory.ActionRequired,
        Urgency = NotificationUrgency.Info,
        Title = "compression_low_detected",
        ReadAt = readAt,
        Source = source,
        CreatedAt = createdAt,
    };

    /// <summary>
    /// Gives <see cref="Source"/> the requested number of active notifications, oldest first, and
    /// has create and archive echo back the row they were handed.
    /// </summary>
    private List<InAppNotification> SeedActiveSource(int activeCount)
    {
        var active = Enumerable
            .Range(0, activeCount)
            .Select(i => Notification(
                "user-1",
                source: Source,
                createdAt: new DateTime(2026, 1, 1, 0, i, 0, DateTimeKind.Utc)))
            .ToList();

        _repository
            .Setup(r => r.GetActiveBySourceAsync("user-1", Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync(active);
        _repository
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => active.FirstOrDefault(n => n.Id == id));
        _repository
            .Setup(r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, NotificationArchiveReason _, CancellationToken __) =>
                active.First(n => n.Id == id));
        _repository
            .Setup(r => r.CreateAsync(
                It.IsAny<InAppNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification entity, CancellationToken _) => entity);

        return active;
    }

    private Task<InAppNotificationDto> CreateFromSourceAsync(string title) =>
        _service.CreateNotificationAsync(
            "user-1",
            InAppNotificationType.MealMatchingSuggestedMatch,
            title,
            category: NotificationCategory.ActionRequired,
            source: Source);

    /// <summary>
    /// A source at its cap used to reject the create outright, so the newest notification was the
    /// one lost and callers that swallow the failure never surfaced it.
    /// </summary>
    [Fact]
    public async Task CreateNotificationAsync_WhenSourceIsAtCap_SupersedesTheOldestAndKeepsTheNewest()
    {
        var active = SeedActiveSource(InAppNotificationService.MaxActiveNotificationsPerSource);

        var created = await CreateFromSourceAsync("eleventh");

        Assert.Equal("eleventh", created.Title);
        _repository.Verify(
            r => r.CreateAsync(
                It.Is<InAppNotification>(e => e.Title == "eleventh" && e.Source == Source),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _repository.Verify(
            r => r.ArchiveAsync(
                active[0].Id, NotificationArchiveReason.Superseded, It.IsAny<CancellationToken>()),
            Times.Once);
        _repository.Verify(
            r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _broadcast.Verify(
            b => b.BroadcastNotificationArchivedAsync(
                "user-1",
                It.Is<InAppNotificationDto>(d => d.Id == active[0].Id),
                NotificationArchiveReason.Superseded),
            Times.Once);
    }

    [Fact]
    public async Task CreateNotificationAsync_WhenSourceIsOneBelowCap_SupersedesNothing()
    {
        SeedActiveSource(InAppNotificationService.MaxActiveNotificationsPerSource - 1);

        var created = await CreateFromSourceAsync("tenth");

        Assert.Equal("tenth", created.Title);
        _repository.Verify(
            r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CreateNotificationAsync_WhenSourceIsOverCap_SupersedesEnoughToLandOnTheCap()
    {
        var active = SeedActiveSource(InAppNotificationService.MaxActiveNotificationsPerSource + 2);

        await CreateFromSourceAsync("newest");

        foreach (var superseded in active.Take(3))
        {
            _repository.Verify(
                r => r.ArchiveAsync(
                    superseded.Id, NotificationArchiveReason.Superseded, It.IsAny<CancellationToken>()),
                Times.Once);
        }

        _repository.Verify(
            r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task MarkAsReadAsync_WhenNotFound_ReturnsFalseAndDoesNotBroadcast()
    {
        _repository
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification?)null);

        var result = await _service.MarkAsReadAsync(Guid.NewGuid(), "user-1");

        Assert.False(result);
        _repository.Verify(
            r => r.MarkAsReadAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _broadcast.Verify(
            b => b.BroadcastNotificationUpdatedAsync(It.IsAny<string>(), It.IsAny<InAppNotificationDto>()),
            Times.Never);
    }

    [Fact]
    public async Task MarkAsReadAsync_WhenOwnedByAnotherUser_ReturnsFalse()
    {
        var entity = Notification("owner");
        _repository
            .Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);

        var result = await _service.MarkAsReadAsync(entity.Id, "someone-else");

        Assert.False(result);
        _repository.Verify(
            r => r.MarkAsReadAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task MarkAsReadAsync_WhenAlreadyRead_ReturnsTrueWithoutReWriting()
    {
        var entity = Notification("user-1", readAt: DateTime.UtcNow);
        _repository
            .Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);

        var result = await _service.MarkAsReadAsync(entity.Id, "user-1");

        Assert.True(result);
        _repository.Verify(
            r => r.MarkAsReadAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _broadcast.Verify(
            b => b.BroadcastNotificationUpdatedAsync(It.IsAny<string>(), It.IsAny<InAppNotificationDto>()),
            Times.Never);
    }

    [Fact]
    public async Task MarkAsReadAsync_WhenUnread_MarksReadAndBroadcasts()
    {
        var entity = Notification("user-1");
        _repository
            .Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);
        _repository
            .Setup(r => r.MarkAsReadAsync(entity.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Notification("user-1", readAt: DateTime.UtcNow));

        var result = await _service.MarkAsReadAsync(entity.Id, "user-1");

        Assert.True(result);
        _repository.Verify(
            r => r.MarkAsReadAsync(entity.Id, It.IsAny<CancellationToken>()),
            Times.Once);
        _broadcast.Verify(
            b => b.BroadcastNotificationUpdatedAsync("user-1", It.IsAny<InAppNotificationDto>()),
            Times.Once);
    }

    [Fact]
    public async Task MarkAllAsReadAsync_BroadcastsEachUpdatedNotificationAndReturnsCount()
    {
        var updated = new List<InAppNotification>
        {
            Notification("user-1", readAt: DateTime.UtcNow),
            Notification("user-1", readAt: DateTime.UtcNow),
        };
        _repository
            .Setup(r => r.MarkAllAsReadAsync("user-1", It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(updated);

        var count = await _service.MarkAllAsReadAsync("user-1");

        Assert.Equal(2, count);
        _broadcast.Verify(
            b => b.BroadcastNotificationUpdatedAsync("user-1", It.IsAny<InAppNotificationDto>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task MarkAllAsReadAsync_WhenNothingUnread_ReturnsZeroAndDoesNotBroadcast()
    {
        _repository
            .Setup(r => r.MarkAllAsReadAsync("user-1", It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<InAppNotification>());

        var count = await _service.MarkAllAsReadAsync("user-1");

        Assert.Equal(0, count);
        _broadcast.Verify(
            b => b.BroadcastNotificationUpdatedAsync(It.IsAny<string>(), It.IsAny<InAppNotificationDto>()),
            Times.Never);
    }

    /// <summary>
    /// The archive path resolved by notification id alone before this guard, so any authenticated
    /// subject could clear another member's notification by forwarding its id — the same forged-id
    /// hole <c>MarkAsReadAsync</c> and <c>ExecuteActionAsync</c> already closed.
    /// </summary>
    [Fact]
    public async Task ArchiveNotificationAsync_WhenOwnedByAnotherUser_ReturnsFalseAndDoesNotArchive()
    {
        var entity = Notification("owner");
        _repository
            .Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);

        var result = await _service.ArchiveNotificationAsync(
            entity.Id, NotificationArchiveReason.Dismissed, "someone-else");

        Assert.False(result);
        _repository.Verify(
            r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _broadcast.Verify(
            b => b.BroadcastNotificationArchivedAsync(
                It.IsAny<string>(),
                It.IsAny<InAppNotificationDto>(),
                It.IsAny<NotificationArchiveReason>()),
            Times.Never);
    }

    [Fact]
    public async Task ArchiveNotificationAsync_WhenNotFound_ReturnsFalseAndDoesNotArchive()
    {
        _repository
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InAppNotification?)null);

        var result = await _service.ArchiveNotificationAsync(
            Guid.NewGuid(), NotificationArchiveReason.Dismissed, "user-1");

        Assert.False(result);
        _repository.Verify(
            r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ArchiveNotificationAsync_WhenOwnedByTheCaller_ArchivesAndBroadcasts()
    {
        var entity = Notification("user-1");
        _repository
            .Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);
        _repository
            .Setup(r => r.ArchiveAsync(
                entity.Id, NotificationArchiveReason.Dismissed, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);

        var result = await _service.ArchiveNotificationAsync(
            entity.Id, NotificationArchiveReason.Dismissed, "user-1");

        Assert.True(result);
        _repository.Verify(
            r => r.ArchiveAsync(
                entity.Id, NotificationArchiveReason.Dismissed, It.IsAny<CancellationToken>()),
            Times.Once);
        _broadcast.Verify(
            b => b.BroadcastNotificationArchivedAsync(
                "user-1", It.IsAny<InAppNotificationDto>(), NotificationArchiveReason.Dismissed),
            Times.Once);
    }

    private const InAppNotificationType HandledType = InAppNotificationType.DataRejectedUploads;

    private static readonly AlertAcknowledgementAuthority Writer =
        new(Guid.NewGuid(), new HashSet<string> { Scope.AlertsReadWrite });

    private InAppNotificationService ServiceWith(INotificationActionHandler? handler) =>
        new(
            _repository.Object,
            _broadcast.Object,
            Mock.Of<INotificationTemplateRegistry>(),
            _bell.Object,
            DeviceText.New(),
            new NotificationActionHandlerTable(handler is null ? [] : [handler]),
            Mock.Of<ILogger<InAppNotificationService>>());

    private Mock<INotificationActionHandler> HandlerReturning(NotificationActionResult result)
    {
        var handler = new Mock<INotificationActionHandler>();
        handler.SetupGet(h => h.NotificationType).Returns(HandledType);
        handler
            .Setup(h => h.HandleAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<AlertAcknowledgementAuthority>(), It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        return handler;
    }

    private InAppNotification Owned(string type, string? sourceId = null)
    {
        var entity = Notification("user-1") with { Type = type, SourceId = sourceId };
        _repository
            .Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);
        _repository
            .Setup(r => r.ArchiveAsync(
                entity.Id, It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);
        return entity;
    }

    private void VerifyArchivedOnce(Guid id, NotificationArchiveReason reason)
    {
        _repository.Verify(
            r => r.ArchiveAsync(id, reason, It.IsAny<CancellationToken>()),
            Times.Once);
        _repository.Verify(
            r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("dismiss", NotificationArchiveReason.Dismissed)]
    [InlineData("navigate", NotificationArchiveReason.Completed)]
    public async Task ExecuteActionAsync_WhenTheTypeHasNoHandler_ArchivesForTheBuiltInAction(
        string actionId, NotificationArchiveReason expected)
    {
        var entity = Owned("glucose.compression_low_review");

        var result = await ServiceWith(null).ExecuteActionAsync(entity.Id, actionId, "user-1", Writer);

        result.Handled.Should().BeTrue();
        VerifyArchivedOnce(entity.Id, expected);
    }

    [Theory]
    [InlineData("dismiss", NotificationArchiveReason.Dismissed)]
    [InlineData("navigate", NotificationArchiveReason.Completed)]
    public async Task ExecuteActionAsync_WhenTheHandlerDeclinesABuiltInAction_ArchivesForIt(
        string actionId, NotificationArchiveReason expected)
    {
        var entity = Owned(HandledType.ToWireString());
        var handler = HandlerReturning(NotificationActionResult.NotHandled);

        var result = await ServiceWith(handler.Object).ExecuteActionAsync(entity.Id, actionId, "user-1", Writer);

        result.Handled.Should().BeTrue();
        handler.Verify(
            h => h.HandleAsync(
                entity.Id, actionId, "user-1", Writer, It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        VerifyArchivedOnce(entity.Id, expected);
    }

    [Fact]
    public async Task ExecuteActionAsync_WhenTheHandlerHandlesDismiss_RunsItAndArchivesOnceWithItsReason()
    {
        var entity = Owned(HandledType.ToWireString());
        var handler = HandlerReturning(new NotificationActionResult(true, NotificationArchiveReason.ConditionMet));

        var result = await ServiceWith(handler.Object).ExecuteActionAsync(entity.Id, "dismiss", "user-1", Writer);

        result.Handled.Should().BeTrue();
        handler.Verify(
            h => h.HandleAsync(
                entity.Id, "dismiss", "user-1", Writer, It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        VerifyArchivedOnce(entity.Id, NotificationArchiveReason.ConditionMet);
    }

    [Fact]
    public async Task ExecuteActionAsync_WhenTheHandlerHandlesDismissWithoutArchiving_LeavesTheNotification()
    {
        var entity = Owned(HandledType.ToWireString());
        var handler = HandlerReturning(NotificationActionResult.HandledNoArchive);

        var result = await ServiceWith(handler.Object).ExecuteActionAsync(entity.Id, "dismiss", "user-1", Writer);

        result.Handled.Should().BeTrue();
        _repository.Verify(
            r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteActionAsync_WhenTheHandlerDeclinesAnotherAction_FailsWithoutArchiving()
    {
        var entity = Owned(HandledType.ToWireString());
        var handler = HandlerReturning(NotificationActionResult.NotHandled);

        var result = await ServiceWith(handler.Object).ExecuteActionAsync(entity.Id, "accept", "user-1", Writer);

        result.Should().Be(NotificationActionResult.NotHandled);
        _repository.Verify(
            r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteActionAsync_WhenTheNotificationBelongsToAnotherUser_RunsNoHandler()
    {
        var entity = Owned(HandledType.ToWireString());
        var handler = HandlerReturning(NotificationActionResult.Dismissed);

        var result = await ServiceWith(handler.Object).ExecuteActionAsync(entity.Id, "dismiss", "someone-else", Writer);

        result.Should().Be(NotificationActionResult.NotHandled);
        handler.Verify(
            h => h.HandleAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<AlertAcknowledgementAuthority>(), It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private readonly Mock<IConnectorFoodEntryRepository> _foodEntries = new();
    private readonly Mock<IMealMatchLinker> _linker = new();

    private InAppNotificationService ServiceWithMealMatching() =>
        ServiceWith(new MealMatchActionHandler(
            _foodEntries.Object, _linker.Object, NullLogger<MealMatchActionHandler>.Instance));

    private void NothingWritten()
    {
        _foodEntries.VerifyNoOtherCalls();
        _linker.VerifyNoOtherCalls();
        _repository.Verify(
            r => r.ArchiveAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteActionAsync_AcceptingAMealMatchWithoutTheTreatmentsWriteScope_IsRefusedAndWritesNothing()
    {
        var entity = Owned(MealMatchType, sourceId: Guid.NewGuid().ToString());
        var caller = new AlertAcknowledgementAuthority(
            Guid.NewGuid(), new HashSet<string> { Scope.AlertsReadWrite, Scope.FoodReadWrite });

        var result = await ServiceWithMealMatching().ExecuteActionAsync(entity.Id, "accept", "user-1", caller);

        result.Should().Be(NotificationActionResult.RefusedFor(Scope.TreatmentsReadWrite));
        NothingWritten();
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("dismiss")]
    [InlineData("ack")]
    public async Task ExecuteActionAsync_WithNoAuthority_IsRefusedAndWritesNothing(string actionId)
    {
        var entity = Owned(MealMatchType, sourceId: Guid.NewGuid().ToString());
        var none = new AlertAcknowledgementAuthority(null, new HashSet<string>());

        var result = await ServiceWithMealMatching().ExecuteActionAsync(entity.Id, actionId, "user-1", none);

        result.Should().Be(NotificationActionResult.RefusedFor(Scope.AlertsReadWrite));
        NothingWritten();
    }

    [Fact]
    public async Task ExecuteActionAsync_DismissingAMealMatchWithoutTheFoodWriteScope_OnlyArchives()
    {
        var entity = Owned(MealMatchType, sourceId: Guid.NewGuid().ToString());

        var result = await ServiceWithMealMatching().ExecuteActionAsync(entity.Id, "dismiss", "user-1", Writer);

        result.Should().Be(NotificationActionResult.Dismissed);
        _foodEntries.VerifyNoOtherCalls();
        _linker.VerifyNoOtherCalls();
        VerifyArchivedOnce(entity.Id, NotificationArchiveReason.Dismissed);
    }

    private const string MealMatchType = "meal_matching.suggested_match";
}
