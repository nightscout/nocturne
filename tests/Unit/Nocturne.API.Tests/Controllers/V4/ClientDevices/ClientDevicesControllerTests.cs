using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.ClientDevices;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.ClientDevices;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.ClientDevices;

[Trait("Category", "Unit")]
public class ClientDevicesControllerTests
{
    private static readonly Guid TenantId = Guid.CreateVersion7();

    private readonly Mock<IClientDeviceService> _service = new();
    private readonly Mock<IAlertAcknowledgementService> _acknowledgement = new();
    private readonly ClientDevicesController _controller;

    public ClientDevicesControllerTests()
    {
        var tenantAccessor = SettableTenantAccessor.Resolved(TenantId);
        _controller = new ClientDevicesController(
            _service.Object,
            _acknowledgement.Object,
            tenantAccessor,
            new Mock<ILogger<ClientDevicesController>>().Object);

        var context = new DefaultHttpContext();
        context.SetAuthContext(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.OAuthAccessToken,
            SubjectId = Guid.CreateVersion7(),
            TokenId = Guid.CreateVersion7(),
        });
        context.SetGrantedScopes(new HashSet<string> { Scope.DeviceNotify });
        _controller.ControllerContext = new ControllerContext { HttpContext = context };
    }

    [Fact]
    public async Task Register_passes_the_credentials_grant_to_the_service()
    {
        var subjectId = _controller.HttpContext.GetSubjectId()!.Value;
        var grantId = _controller.HttpContext.GetAuthContext()!.TokenId;
        var request = new RegisterDeviceRequest
        {
            InstallId = "install-1",
            Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify],
        };

        _service
            .Setup(s => s.RegisterAsync(
                subjectId, request, It.IsAny<IReadOnlySet<string>>(), grantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClientDeviceDto { Id = Guid.CreateVersion7(), InstallId = request.InstallId });

        var result = await _controller.Register(request, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        _service.Verify(s => s.RegisterAsync(
            subjectId, request, It.IsAny<IReadOnlySet<string>>(), grantId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetActiveIntents_labels_each_intent_with_what_the_owners_press_does(bool forEveryone)
    {
        var subjectId = _controller.HttpContext.GetSubjectId()!.Value;
        var deviceId = Guid.CreateVersion7();
        _service
            .Setup(s => s.GetActiveIntentsAsync(deviceId, subjectId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeviceActionIntent>
            {
                new() { ExcursionId = Guid.CreateVersion7() },
                new() { ExcursionId = Guid.CreateVersion7() },
            });
        _acknowledgement
            .Setup(a => a.AcknowledgesForEveryoneAsync(
                TenantId,
                It.Is<AlertAcknowledgementAuthority>(c => c.SubjectId == subjectId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(forEveryone);

        var result = await _controller.GetActiveIntents(deviceId, CancellationToken.None);

        var intents = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<List<DeviceActionIntent>>().Subject;
        intents.Should().HaveCount(2)
            .And.OnlyContain(i => i.AcknowledgesForEveryone == forEveryone);
    }

    [Theory]
    [InlineData(Scope.DeviceNotify, false)]
    [InlineData(Scope.AlertsRead, true)]
    [InlineData(Scope.AlertsReadWrite, true)]
    public async Task GetActiveIntents_says_whether_the_credential_may_read_alerts(string scope, bool reads)
    {
        var subjectId = _controller.HttpContext.GetSubjectId()!.Value;
        var deviceId = Guid.CreateVersion7();
        _controller.HttpContext.SetGrantedScopes(new HashSet<string> { scope });
        _service
            .Setup(s => s.GetActiveIntentsAsync(deviceId, subjectId, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await _controller.GetActiveIntents(deviceId, CancellationToken.None);

        _service.Verify(s => s.GetActiveIntentsAsync(deviceId, subjectId, reads, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetActiveIntents_tells_an_alert_screen_which_scope_it_lacks()
    {
        _service
            .Setup(s => s.GetActiveIntentsAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<DeviceActionIntent>?)null);

        var result = await _controller.GetActiveIntents(Guid.CreateVersion7(), CancellationToken.None);

        var problem = result.Result.Should().BeOfType<ScopeForbiddenResult>().Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(403);
        problem.Extensions["code"].Should().Be(ScopeForbiddenResult.MissingScopeCode);
    }

    [Theory]
    [InlineData(AuthType.SessionCookie, false, true)]
    [InlineData(AuthType.SessionCookie, true, false)]
    [InlineData(AuthType.RemoteSession, false, false)]
    [InlineData(AuthType.OAuthAccessToken, false, false)]
    [InlineData(AuthType.DirectGrant, false, false)]
    public async Task Revoke_says_who_asks(AuthType type, bool handedOff, bool accountHolder)
    {
        var (subjectId, deviceId, tokenId) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        _controller.HttpContext.SetAuthContext(new AuthContext
        {
            IsAuthenticated = true, AuthType = type, SubjectId = subjectId, TokenId = tokenId, IsHandedOff = handedOff,
        });
        Guid? grantId = type is AuthType.OAuthAccessToken or AuthType.DirectGrant ? tokenId : null;
        _service
            .Setup(s => s.DeleteAsync(deviceId, subjectId, grantId, accountHolder, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DeviceRemoval.Removed);

        (await _controller.Revoke(deviceId, CancellationToken.None)).Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task Revoke_asks_a_session_from_a_sign_in_link_to_sign_in()
    {
        var factory = new Mock<ProblemDetailsFactory>();
        factory
            .Setup(f => f.CreateProblemDetails(
                It.IsAny<HttpContext>(), 403, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new ProblemDetails());
        _controller.HttpContext.RequestServices = new ServiceCollection().AddSingleton(factory.Object).BuildServiceProvider();
        _controller.HttpContext.SetAuthContext(new AuthContext
        {
            IsAuthenticated = true, AuthType = AuthType.SessionCookie, SubjectId = Guid.CreateVersion7(), IsHandedOff = true,
        });
        _service
            .Setup(s => s.DeleteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DeviceRemoval.NeedsAccountHolder);

        var answer = (await _controller.Revoke(Guid.CreateVersion7(), CancellationToken.None)).Should().BeOfType<ObjectResult>().Subject;

        answer.StatusCode.Should().Be(403);
        answer.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions["code"].Should().Be(RequireInteractiveSessionAttribute.SignInRequiredCode);
    }

    [Theory]
    [InlineData(DeviceRemoval.NotFound, typeof(NotFoundResult))]
    [InlineData(DeviceRemoval.NeedsAccountHolder, typeof(ForbidResult))]
    public async Task Revoke_answers_why_the_device_stays(DeviceRemoval removal, Type answer)
    {
        _service
            .Setup(s => s.DeleteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(removal);

        (await _controller.Revoke(Guid.CreateVersion7(), CancellationToken.None)).Should().BeOfType(answer);
    }
}
