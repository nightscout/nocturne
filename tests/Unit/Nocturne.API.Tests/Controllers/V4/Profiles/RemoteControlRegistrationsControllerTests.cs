using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

/// <summary>
/// A registration is written with the profile write scope and read with the profile read scope, and each
/// write announces the current profile document, which now serves it.
/// </summary>
public sealed class RemoteControlRegistrationsControllerTests
{
    private static readonly AuthContext Member = new() { IsAuthenticated = true, AuthType = AuthType.SessionCookie };

    private readonly Mock<IRemoteControlRegistrationRepository> _repository = new();
    private readonly Mock<IProfileProjectionService> _profiles = new();
    private readonly Mock<IRecordChangePublisher> _changes = new();
    private readonly RemoteControlRegistrationsController _controller;

    public RemoteControlRegistrationsControllerTests()
    {
        _profiles.Setup(p => p.GetCurrentProfileAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Profile { Id = "doc" });
        _controller = new RemoteControlRegistrationsController(new RemoteControlRegistrations(
            _repository.Object, _profiles.Object, _changes.Object, NullLogger<RemoteControlRegistrations>.Instance))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }

    private static RemoteControlRegistration Body() =>
        new() { DeviceToken = "fake-token", BundleIdentifier = "org.example.Trio", IsAPNSProduction = true };

    [Theory]
    [InlineData(nameof(RemoteControlRegistrationsController.PutRemoteControlRegistration))]
    [InlineData(nameof(RemoteControlRegistrationsController.DeleteRemoteControlRegistration))]
    public void AWriteNeedsTherapyReadWrite(string action)
    {
        ActionGate.Evaluate(typeof(RemoteControlRegistrationsController), action, new HashSet<string> { Scope.TherapyRead }, Member)
            .ShouldBeScopeRefusal(Scope.TherapyReadWrite);

        ActionGate.Evaluate(typeof(RemoteControlRegistrationsController), action, new HashSet<string> { Scope.TherapyReadWrite }, Member)
            .Should().BeNull();
    }

    [Theory]
    [InlineData(nameof(RemoteControlRegistrationsController.GetRemoteControlRegistrations))]
    [InlineData(nameof(RemoteControlRegistrationsController.GetRemoteControlRegistration))]
    public void AReadNeedsTherapyRead(string action)
    {
        ActionGate.Evaluate(typeof(RemoteControlRegistrationsController), action, new HashSet<string> { Scope.GlucoseRead }, Member)
            .ShouldBeScopeRefusal(Scope.TherapyRead);

        ActionGate.Evaluate(typeof(RemoteControlRegistrationsController), action, new HashSet<string> { Scope.TherapyRead }, Member)
            .Should().BeNull();
    }

    [Fact]
    public async Task AnUnknownDataSource_IsNotFound_ToReadAndToDelete()
    {
        (await _controller.GetRemoteControlRegistration("trio")).Result.Should().BeOfType<NotFoundResult>();
        (await _controller.DeleteRemoteControlRegistration("trio")).Should().BeOfType<NotFoundResult>();

        _changes.Verify(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, typeof(CreatedAtActionResult))]
    [InlineData(false, typeof(OkObjectResult))]
    public async Task APut_StoresTheBodyUnderTheRoutesDataSource_AndAnnouncesTheCurrentDocument(bool created, Type expected)
    {
        _repository.Setup(r => r.PutAsync(It.IsAny<RemoteControlRegistration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RemoteControlRegistration r, CancellationToken _) => new RemoteControlRegistrationWrite(r, created));
        var body = Body();
        body.DataSource = "ignored";

        var result = await _controller.PutRemoteControlRegistration("trio", body);

        result.Result.Should().BeOfType(expected);
        _repository.Verify(r => r.PutAsync(It.Is<RemoteControlRegistration>(x => x.DataSource == "trio"), It.IsAny<CancellationToken>()));
        _changes.Verify(c => c.PublishAsync(
            It.Is<RecordsChanged>(b => b.Changes.Single().RecordType == typeof(Profile)
                && ((Profile)b.Changes.Single().Updated.Single()).Id == "doc"),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task APutToADataSourceLongerThanItsColumn_IsRefused()
    {
        var result = await _controller.PutRemoteControlRegistration(new string('s', 257), Body());

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        _repository.Verify(r => r.PutAsync(It.IsAny<RemoteControlRegistration>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ADelete_AnnouncesTheCurrentDocument()
    {
        _repository.Setup(r => r.DeleteAsync("trio", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await _controller.DeleteRemoteControlRegistration("trio")).Should().BeOfType<NoContentResult>();

        _changes.Verify(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
