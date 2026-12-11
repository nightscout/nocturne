using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.NotificationActionHandlers;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// Pins what <see cref="NotificationsController.ExecuteAction"/> answers through
/// <see cref="NotificationActionAccess"/>, with the real handlers' scope declarations. A caller admitted
/// only by <c>device.notify</c> reaches the dispatcher for an <c>alert.firing</c> notification, and on any
/// other type of its own it may only <c>dismiss</c>, which is the plain archive and runs no handler.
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

    internal static NotificationActionAccess RealAccess(IAlertAcknowledgementService acknowledgements) =>
        new(
            [
                new MealMatchActionHandler(
                    Mock.Of<IConnectorFoodEntryRepository>(),
                    Mock.Of<IMealMatchLinker>(),
                    NullLogger<MealMatchActionHandler>.Instance),
                new AlertActionHandler(
                    acknowledgements,
                    Mock.Of<ITenantAccessor>(),
                    Mock.Of<IHttpContextAccessor>(),
                    NullLogger<AlertActionHandler>.Instance),
            ],
            acknowledgements,
            Mock.Of<ITenantAccessor>());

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
            RealAccess(Mock.Of<IAlertAcknowledgementService>()),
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

    private void ArchiveSucceeds(Guid id) =>
        _notifications
            .Setup(s => s.ArchiveNotificationAsync(
                id, NotificationArchiveReason.Dismissed, Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

    private void NothingRan()
    {
        _notifications.Verify(
            s => s.ExecuteActionAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _notifications.Verify(
            s => s.ArchiveNotificationAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private void ActionReturns(Guid id, string actionId, NotificationActionResult result) =>
        _notifications
            .Setup(s => s.ExecuteActionAsync(id, actionId, Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    [Fact]
    public async Task AcceptingAMealMatchWithoutTheTreatmentsWriteScope_IsForbiddenNamingThatScopeWithoutDispatching()
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, MealMatchType);
        ActionSucceeds(id, "accept");
        ArchiveSucceeds(id);

        var result = await CreateController(AlertsWriter).ExecuteAction(id, "accept");

        result.ShouldBeScopeRefusal(Scope.TreatmentsReadWrite);
        NothingRan();
    }

    [Fact]
    public async Task AcceptingAMealMatchWithTheTreatmentsWriteScope_Dispatches()
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, MealMatchType);
        ActionSucceeds(id, "accept");

        var result = await CreateController(new HashSet<string> { Scope.AlertsReadWrite, Scope.TreatmentsReadWrite })
            .ExecuteAction(id, "accept");

        result.Should().BeOfType<NoContentResult>();
        _notifications.Verify(
            s => s.ExecuteActionAsync(id, "accept", Subject.ToString(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DismissingAMealMatchWithoutTheFoodWriteScope_ArchivesWithoutRunningTheHandlersFoodWrite()
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, MealMatchType);
        ActionSucceeds(id, "dismiss");
        ArchiveSucceeds(id);

        var result = await CreateController(AlertsWriter).ExecuteAction(id, "dismiss");

        result.Should().BeOfType<NoContentResult>();
        _notifications.Verify(
            s => s.ArchiveNotificationAsync(
                id, NotificationArchiveReason.Dismissed, Subject.ToString(), It.IsAny<CancellationToken>()),
            Times.Once);
        _notifications.Verify(
            s => s.ExecuteActionAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ANotificationOrActionNoOneHandles_IsNotFound()
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, MealMatchType);
        ActionReturns(id, "review", NotificationActionResult.NotHandled);

        var result = await CreateController(AlertsWriter).ExecuteAction(id, "review");

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task ANotificationTheCallerDoesNotOwn_IsNotFoundWithoutDispatching()
    {
        var id = Guid.CreateVersion7();
        ActionSucceeds(id, "accept");

        var result = await CreateController(new HashSet<string> { Scope.FullAccess }).ExecuteAction(id, "accept");

        result.Should().BeOfType<NotFoundResult>();
        NothingRan();
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("review")]
    [InlineData("navigate")]
    public async Task DeviceNotifyOnly_AnyActionButDismissOnANonAlertNotification_IsForbiddenWithoutDispatching(
        string actionId)
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, MealMatchType);
        // Arranged to succeed, so a lost narrowing shows up as the dispatch or archive it would
        // allow rather than as the 404 an unstubbed service returns.
        ActionSucceeds(id, actionId);
        ArchiveSucceeds(id);

        var result = await CreateController(DeviceNotifyOnly).ExecuteAction(id, actionId);

        result.ShouldBeScopeRefusal(Scope.AlertsReadWrite);
        NothingRan();
    }

    [Theory]
    [InlineData("external.app")]
    [InlineData("system.release_installed")]
    [InlineData("system.update_available")]
    [InlineData("alert.firing")]
    public async Task DeviceNotifyOnly_DismissingItsOwnNotification_IsThePlainArchive(string type)
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, type);
        ActionSucceeds(id, NotificationActionId.Dismiss.ToWireString());
        ArchiveSucceeds(id);

        var result = await CreateController(DeviceNotifyOnly).ExecuteAction(id, NotificationActionId.Dismiss.ToWireString());

        result.Should().BeOfType<NoContentResult>();
        _notifications.Verify(
            s => s.ArchiveNotificationAsync(
                id, NotificationArchiveReason.Dismissed, Subject.ToString(), It.IsAny<CancellationToken>()),
            Times.Once);
        _notifications.Verify(
            s => s.ExecuteActionAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a handler's dismiss may write its own domain, which device.notify does not reach");
    }

    [Fact]
    public async Task DeviceNotifyOnly_DismissingAMealMatch_ArchivesWithoutRunningTheHandlersFoodWrite()
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, MealMatchType);
        ActionSucceeds(id, "DISMISS");
        ArchiveSucceeds(id);

        var result = await CreateController(DeviceNotifyOnly).ExecuteAction(id, "DISMISS");

        result.Should().BeOfType<NoContentResult>();
        _notifications.Verify(
            s => s.ArchiveNotificationAsync(
                id, NotificationArchiveReason.Dismissed, Subject.ToString(), It.IsAny<CancellationToken>()),
            Times.Once);
        _notifications.Verify(
            s => s.ExecuteActionAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "MealMatchActionHandler's dismiss moves the food entry out of Pending");
    }

    [Fact]
    public async Task DeviceNotifyOnly_DismissingANotificationTheArchiveCannotFind_IsNotFound()
    {
        var id = Guid.CreateVersion7();
        NotificationIsOfType(id, "external.app");
        _notifications
            .Setup(s => s.ArchiveNotificationAsync(
                id, NotificationArchiveReason.Dismissed, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, NotificationArchiveReason _, string userId, CancellationToken _) =>
                userId != Subject.ToString());

        var result = await CreateController(DeviceNotifyOnly).ExecuteAction(id, NotificationActionId.Dismiss.ToWireString());

        result.Should().BeOfType<NotFoundResult>(
            "the archive is confined to the caller's own subject, and found nothing to archive there");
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

        var result = await CreateController(new HashSet<string> { Scope.AlertsReadWrite, Scope.FoodReadWrite })
            .ExecuteAction(id, actionId);

        result.Should().BeOfType<NoContentResult>();
        _notifications.Verify(
            s => s.ExecuteActionAsync(id, actionId, Subject.ToString(), It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
