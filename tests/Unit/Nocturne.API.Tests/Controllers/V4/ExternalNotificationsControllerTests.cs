using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Notifications.External;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class ExternalNotificationsControllerTests
{
    [Fact]
    public async Task A_sender_name_cut_to_the_limit_never_ends_on_half_a_surrogate_pair()
    {
        var clientId = "client-1";
        var clients = new Mock<IOAuthClientRepository>();
        clients.Setup(c => c.FindByClientIdAsync(clientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthClientRecord(
                Guid.NewGuid(), Guid.NewGuid(), clientId, null, new string('a', 99) + "\U0001F600tail", null, null, null,
                null, true, [], DateTime.UtcNow, DateTime.UtcNow));
        var notifications = new Mock<IExternalNotificationService>();
        ExternalNotificationSender? sender = null;
        notifications
            .Setup(n => n.SendAsync(
                It.IsAny<ExternalNotificationSender>(), It.IsAny<TenantContext>(), It.IsAny<ExternalNotificationRequest>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<ExternalNotificationSender, TenantContext, ExternalNotificationRequest, Guid?, CancellationToken>(
                (s, _, _, _, _) => sender = s)
            .ReturnsAsync(ExternalNotificationOutcome<ExternalNotificationSendResult>.Done(new(0, [])));
        var http = new DefaultHttpContext();
        http.Items[AuthContextKeys.AuthContext] = new AuthContext
        {
            AuthType = AuthType.OAuthAccessToken,
            SubjectId = Guid.NewGuid(),
            ClientId = clientId,
            TokenId = Guid.NewGuid(),
        };
        http.SetTenantContext(new TenantContext(Guid.NewGuid(), "t", "T", true, IsDemo: false));
        var controller = new ExternalNotificationsController(notifications.Object, clients.Object)
        {
            ControllerContext = new() { HttpContext = http },
        };

        await controller.Send(new ExternalNotificationRequest { Key = "k", Title = "t", Body = "b" }, CancellationToken.None);

        sender.Should().NotBeNull();
        sender!.Name.Should().Be(new string('a', 99));
    }
}
