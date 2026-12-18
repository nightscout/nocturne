using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

[Trait("Category", "Unit")]
public class NotificationsControllerBellSettingsTests
{
    private static readonly Guid Subject = Guid.CreateVersion7();

    private readonly Mock<INotificationBellMuteRepository> _mutes = new();
    private readonly Mock<IInAppNotificationRepository> _notifications = new();

    private NotificationsController CreateController(Guid? subjectId)
    {
        _mutes.Setup(m => m.GetMutedTypesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());
        _notifications.Setup(r => r.GetActiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = subjectId };

        return new NotificationsController(
            Mock.Of<IInAppNotificationService>(),
            new NotificationActionAccess(new NotificationActionHandlerTable([]), Mock.Of<IAlertAcknowledgementService>(), Mock.Of<ITenantAccessor>()),
            new NotificationBell(
                _mutes.Object,
                new NotificationTemplateRegistry().AddBuiltInTemplates(),
                _notifications.Object,
                Mock.Of<ISignalRBroadcastService>(),
                NullLogger<NotificationBell>.Instance),
            Mock.Of<ILogger<NotificationsController>>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Fact]
    public async Task TurningOffATypeThatCanBeTurnedOffStoresItForTheCaller()
    {
        var result = await CreateController(Subject).SetBellSetting(
            new SetNotificationBellRequest(InAppNotificationType.MealMatchingSuggestedMatch, false));

        result.Should().BeOfType<NoContentResult>();
        _mutes.Verify(m => m.SetMutedAsync(
            Subject, InAppNotificationType.MealMatchingSuggestedMatch.ToWireString(), true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(InAppNotificationType.AlertFiring)]
    [InlineData(InAppNotificationType.AlertHeld)]
    [InlineData(InAppNotificationType.AlertsDeviceClockAhead)]
    public async Task TurningOffATypeThatAlwaysShowsIsRefused(InAppNotificationType type)
    {
        var result = await CreateController(Subject).SetBellSetting(new SetNotificationBellRequest(type, false));

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _mutes.Verify(m => m.SetMutedAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACallerWithoutASubjectReadsAndWritesNothing()
    {
        var controller = CreateController(null);

        (await controller.GetBellSettings()).Result.Should().BeOfType<UnauthorizedResult>();
        (await controller.SetBellSetting(new SetNotificationBellRequest(InAppNotificationType.MealMatchingSuggestedMatch, false)))
            .Should().BeOfType<UnauthorizedResult>();
        _mutes.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TheReadIsTheCallersOwnSettings()
    {
        var result = await CreateController(Subject).GetBellSettings();

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<IReadOnlyList<NotificationBellSetting>>()
            .Which.Should().HaveCount(Enum.GetValues<InAppNotificationType>().Length);
        _mutes.Verify(m => m.GetMutedTypesAsync(Subject, It.IsAny<CancellationToken>()), Times.Once);
    }
}
