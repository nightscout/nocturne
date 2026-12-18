using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

[Trait("Category", "Unit")]
public class NotificationsControllerMarkAllReadTests
{
    private static readonly Guid Subject = Guid.CreateVersion7();

    private readonly Mock<IInAppNotificationService> _service = new();

    private NotificationsController CreateController(Guid? subjectId)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = subjectId };
        return new NotificationsController(
            _service.Object,
            new NotificationActionAccess(new NotificationActionHandlerTable([]), Mock.Of<IAlertAcknowledgementService>(), Mock.Of<ITenantAccessor>()),
            Mock.Of<INotificationBell>(),
            Mock.Of<ILogger<NotificationsController>>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Fact]
    public async Task TheCallersNotificationsAreMarkedRead()
    {
        var result = await CreateController(Subject).MarkAllAsRead();

        result.Should().BeOfType<NoContentResult>();
        _service.Verify(s => s.MarkAllAsReadAsync(
            Subject.ToString(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACallerWithoutASubjectIsRefused()
    {
        var result = await CreateController(null).MarkAllAsRead();

        result.Should().BeOfType<UnauthorizedResult>();
        _service.VerifyNoOtherCalls();
    }
}
