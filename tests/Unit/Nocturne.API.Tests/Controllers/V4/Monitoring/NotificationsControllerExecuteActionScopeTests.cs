using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// Pins the type narrowing on <see cref="NotificationsController.ExecuteAction"/>. Its
/// <c>[RequireScope]</c> gate accepts <c>device.notify</c> alongside <c>alerts.readwrite</c> so a
/// read-only member or the desktop Companion can acknowledge a firing alert, but the action it
/// guards is a dispatcher: <c>InAppNotificationService.ExecuteActionAsync</c> routes on the
/// notification's type to whichever <c>INotificationActionHandler</c> is registered, and those
/// handlers mutate their own domains — <c>MealMatchActionHandler</c>'s <c>dismiss</c>
/// rewrites the connector food entry's status. So a caller admitted only by <c>device.notify</c>
/// reaches the dispatcher for an <c>alert.firing</c> notification and nothing else.
/// </summary>
[Trait("Category", "Unit")]
public class NotificationsControllerExecuteActionScopeTests
{
    /// <summary><c>MealMatchActionHandler.NotificationType</c>, a property rather than a
    /// constant, so it is repeated here to be usable in <see cref="InlineDataAttribute"/>.</summary>
    private const string MealMatchType = "meal_matching.suggested_match";

    private static readonly Guid Subject = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private readonly Mock<IInAppNotificationService> _notifications = new();

    /// <summary>
    /// The scopes a read-only member or the Companion's grant resolves to: <c>device.notify</c>
    /// admits it through the gate, and no alert write scope.
    /// </summary>
    private static readonly HashSet<string> DeviceNotifyOnly =
        [Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify];

    private static readonly HashSet<string> AlertsWriter = [Scope.AlertsReadWrite];

    private NotificationsController CreateController(IReadOnlySet<string> grantedScopes)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = Subject,
        };
        httpContext.Items["GrantedScopes"] = grantedScopes;

        return new NotificationsController(
            _notifications.Object,
            Mock.Of<INotificationBell>(),
            Mock.Of<ILogger<NotificationsController>>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private void NotificationIsOfType(Guid id, string type) =>
        _notifications
            .Setup(s => s.GetNotificationTypeAsync(id, Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(type);

    private void ActionSucceeds(Guid id, string actionId) =>
        _notifications
            .Setup(s => s.ExecuteActionAsync(id, actionId, Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(NotificationActionResult.Completed);

    private void ActionReturns(Guid id, string actionId, NotificationActionResult result) =>
        _notifications
            .Setup(s => s.ExecuteActionAsync(id, actionId, Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    [Fact]
    public async Task AHandlerRefusalForAScope_IsForbiddenNamingThatScope()
    {
        var id = Guid.CreateVersion7();
        ActionReturns(id, "accept", NotificationActionResult.RefusedFor(Scope.TreatmentsReadWrite));

        var result = await CreateController(AlertsWriter).ExecuteAction(id, "accept");

        result.ShouldBeScopeRefusal(Scope.TreatmentsReadWrite);
    }

    [Fact]
    public async Task ANotificationOrActionNoOneHandles_IsNotFound()
    {
        var id = Guid.CreateVersion7();
        ActionReturns(id, "accept", NotificationActionResult.NotHandled);

        var result = await CreateController(AlertsWriter).ExecuteAction(id, "accept");

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task DeviceNotifyOnly_OnANonAlertNotification_IsForbiddenWithoutDispatching()
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, MealMatchType);
        // Arranged to succeed, so a lost narrowing shows up as the dispatch it would allow rather
        // than as the 404 an unstubbed dispatcher returns.
        ActionSucceeds(id, "dismiss");

        var result = await CreateController(DeviceNotifyOnly).ExecuteAction(id, "dismiss");

        result.Should().BeOfType<ScopeForbiddenResult>(
            "device.notify buys the excursion acknowledgement, not the meal-match handler's dismiss");
        _notifications.Verify(
            s => s.ExecuteActionAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DeviceNotifyOnly_OnAnAlertNotification_Dispatches()
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, InAppNotificationType.AlertFiring.ToWireString());
        ActionSucceeds(id, NotificationActionId.Ack.ToWireString());

        var result = await CreateController(DeviceNotifyOnly)
            .ExecuteAction(id, NotificationActionId.Ack.ToWireString());

        result.Should().BeOfType<NoContentResult>();
        _notifications.Verify(
            s => s.ExecuteActionAsync(
                id, NotificationActionId.Ack.ToWireString(), Subject.ToString(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DeviceNotifyOnly_OnANotificationTheCallerDoesNotOwn_IsNotFound()
    {
        var id = Guid.CreateVersion7();
        _notifications
            .Setup(s => s.GetNotificationTypeAsync(id, Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var result = await CreateController(DeviceNotifyOnly).ExecuteAction(id, "accept");

        result.Should().BeOfType<NotFoundResult>();
    }

    [Theory]
    [InlineData(MealMatchType, "dismiss")]
    [InlineData("alert.firing", "ack")]
    public async Task AlertsReadWrite_DispatchesEveryNotificationType(string type, string actionId)
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, type);
        ActionSucceeds(id, actionId);

        var result = await CreateController(AlertsWriter).ExecuteAction(id, actionId);

        result.Should().BeOfType<NoContentResult>();
        _notifications.Verify(
            s => s.ExecuteActionAsync(id, actionId, Subject.ToString(), It.IsAny<CancellationToken>()),
            Times.Once);
        _notifications.Verify(
            s => s.GetNotificationTypeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "the narrowing is only for a caller the capability scope admitted");
    }
}
