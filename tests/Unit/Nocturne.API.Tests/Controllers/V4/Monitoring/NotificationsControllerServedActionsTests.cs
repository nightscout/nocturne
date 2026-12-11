using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// The list a credential is served and what <see cref="NotificationsController.ExecuteAction"/> answers
/// it are one rule: every served action the server runs succeeds, and every stored action left out is
/// refused.
/// </summary>
[Trait("Category", "Unit")]
public class NotificationsControllerServedActionsTests
{
    private static readonly Guid Subject = Guid.CreateVersion7();

    private readonly Mock<IInAppNotificationService> _notifications = new();
    private readonly Mock<IAlertAcknowledgementService> _acknowledgements = new();

    private static readonly InAppNotificationDto[] Stored =
    [
        Notification("alert.firing", "ack", "dismiss"),
        Notification("meal_matching.suggested_match", "accept", "review", "dismiss"),
        Notification("external.app", "navigate", "dismiss"),
        Notification("glucose.compression_low_review", "review"),
        Notification("api_key.rotation", "manage-keys"),
        Notification("system.release_installed", "release_notes", "dismiss"),
    ];

    private static InAppNotificationDto Notification(string type, params string[] actionIds) => new()
    {
        Id = Guid.CreateVersion7(),
        Type = type,
        Actions = [.. actionIds.Select(id => new NotificationActionDto { ActionId = id, Label = id })],
    };

    public static TheoryData<string[]> Credentials => new()
    {
        new[] { Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify },
        new[] { Scope.AlertsReadWrite },
        new[] { Scope.AlertsReadWrite, Scope.FoodReadWrite, Scope.TreatmentsReadWrite },
    };

    private NotificationsController CreateController(IReadOnlySet<string> grantedScopes)
    {
        _notifications
            .Setup(s => s.GetActiveNotificationsAsync(Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Stored.ToList());
        foreach (var notification in Stored)
        {
            _notifications
                .Setup(s => s.GetNotificationTypeAsync(notification.Id, Subject.ToString(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(notification.Type);
        }

        _notifications
            .Setup(s => s.ExecuteActionAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(NotificationActionResult.Completed);
        _notifications
            .Setup(s => s.ArchiveNotificationAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = Subject };
        httpContext.Items["GrantedScopes"] = grantedScopes;

        return new NotificationsController(
            _notifications.Object,
            NotificationsControllerExecuteActionScopeTests.RealAccess(_acknowledgements.Object),
            Mock.Of<INotificationBell>(),
            Mock.Of<ILogger<NotificationsController>>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private static List<InAppNotificationDto> Listed(ActionResult<List<InAppNotificationDto>> result) =>
        (List<InAppNotificationDto>)result.Result.Should().BeOfType<OkObjectResult>().Subject.Value!;

    private static bool OnlyOpensPage(string actionId) => actionId.ParseNotificationActionId()?.OnlyOpensPage() == true;

    [Theory]
    [MemberData(nameof(Credentials))]
    public async Task EveryServedActionTheServerRunsSucceeds(string[] scopes)
    {
        var controller = CreateController(scopes.ToHashSet());

        var served = Listed(await controller.GetNotifications());

        var runs = served
            .SelectMany(n => n.Actions.Where(a => !OnlyOpensPage(a.ActionId)).Select(a => (n.Id, a.ActionId)))
            .ToList();
        runs.Should().NotBeEmpty();
        foreach (var (id, actionId) in runs)
        {
            var result = await controller.ExecuteAction(id, actionId);
            result.Should().BeOfType<NoContentResult>($"{actionId} was served for {string.Join(' ', scopes)}");
        }
    }

    [Theory]
    [MemberData(nameof(Credentials))]
    public async Task EveryStoredActionLeftOutIsRefused(string[] scopes)
    {
        var controller = CreateController(scopes.ToHashSet());

        var served = Listed(await controller.GetNotifications())
            .SelectMany(n => n.Actions.Select(a => (n.Id, a.ActionId)))
            .ToHashSet();
        var leftOut = Stored
            .SelectMany(n => n.Actions.Select(a => (n.Id, a.ActionId)))
            .Where(run => !served.Contains(run))
            .ToList();

        foreach (var (id, actionId) in leftOut)
        {
            var result = await controller.ExecuteAction(id, actionId);
            result.Should().BeOfType<ScopeForbiddenResult>($"{actionId} was not served for {string.Join(' ', scopes)}");
        }
    }

    [Fact]
    public async Task ADeviceNotifyCredentialIsServedOnlyWhatItCanRunAndThePagesItCanOpen()
    {
        _acknowledgements
            .Setup(a => a.AcknowledgesForEveryoneAsync(
                It.IsAny<Guid>(), It.IsAny<AlertAcknowledgementAuthority>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var controller = CreateController(new HashSet<string> { Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify });

        var served = Listed(await controller.GetNotifications());

        served.Select(n => string.Join(',', n.Actions.Select(a => $"{a.ActionId}:{a.Label}"))).Should().Equal(
            "ack:mute_for_me,dismiss:dismiss",
            "review:review,dismiss:dismiss",
            "dismiss:dismiss",
            "review:review",
            "",
            "release_notes:release_notes,dismiss:dismiss");
        (await controller.ExecuteAction(Stored[1].Id, "accept")).ShouldBeScopeRefusal(Scope.AlertsReadWrite);
    }

    [Fact]
    public async Task ACreatedNotificationIsReturnedWithTheActionsTheCreatorCanRun()
    {
        var created = Notification("meal_matching.suggested_match", "accept", "review", "dismiss");
        _notifications
            .Setup(s => s.CreateNotificationAsync(
                Subject.ToString(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(created);
        var controller = CreateController(new HashSet<string> { Scope.AlertsReadWrite });

        var result = await controller.CreateNotification(
            new CreateNotificationRequest { Type = created.Type, Title = "t" }, CancellationToken.None);

        var body = (InAppNotificationDto)result.Should().BeOfType<CreatedResult>().Subject.Value!;
        body.Actions.Select(a => a.ActionId).Should().Equal("review", "dismiss");
    }
}
