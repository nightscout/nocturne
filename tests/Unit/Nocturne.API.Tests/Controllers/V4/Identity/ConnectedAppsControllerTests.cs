using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.ClientDevices;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// The connected apps list. Its revoke is pinned with the OAuth grants route's in
/// <see cref="Nocturne.API.Tests.Authorization.OAuthControllerAndConnectedAppsRevokeTests"/>.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectedAppsControllerTests
{
    private readonly Mock<IOAuthGrantService> _grantService = new();
    private readonly Mock<IClientDeviceService> _deviceService = new();
    private readonly Guid _callerSubjectId = Guid.CreateVersion7();

    [Fact]
    public async Task List_reports_each_apps_paired_device_count_from_one_grouped_lookup()
    {
        var grantA = Guid.CreateVersion7();
        var grantB = Guid.CreateVersion7();
        _grantService
            .Setup(s => s.GetGrantsForSubjectAsync(_callerSubjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new OAuthGrantInfo
                {
                    Id = grantA,
                    SubjectId = _callerSubjectId,
                    GrantType = OAuthGrantTypes.App,
                    ClientDisplayName = "Prelude",
                },
                new OAuthGrantInfo
                {
                    Id = grantB,
                    SubjectId = _callerSubjectId,
                    GrantType = OAuthGrantTypes.App,
                    ClientDisplayName = "Companion",
                },
            ]);
        var controller = CreateController();
        _deviceService
            .Setup(s => s.GetDeviceCountsByGrantAsync(
                It.Is<IReadOnlyCollection<Guid>>(ids =>
                    ids.Count == 2 && ids.Contains(grantA) && ids.Contains(grantB)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, int> { [grantA] = 3 });

        var result = await controller.List(CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var apps = ok.Value.Should().BeAssignableTo<List<ConnectedAppDto>>().Subject;
        apps.Single(a => a.GrantId == grantA).DeviceCount.Should().Be(3);
        apps.Single(a => a.GrantId == grantB).DeviceCount.Should().Be(0);
        _deviceService.Verify(
            s => s.GetDeviceCountsByGrantAsync(
                It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task List_omits_stored_scopes_a_client_cannot_hold()
    {
        _grantService
            .Setup(s => s.GetGrantsForSubjectAsync(_callerSubjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new OAuthGrantInfo
                {
                    Id = Guid.CreateVersion7(),
                    SubjectId = _callerSubjectId,
                    GrantType = OAuthGrantTypes.App,
                    Scopes = [Scope.RolesManage, Scope.TreatmentsRead, Scope.AuditRead],
                },
            ]);

        var result = await CreateController().List(CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var apps = ok.Value.Should().BeAssignableTo<List<ConnectedAppDto>>().Subject;
        apps.Single().Scopes.Should().Equal(Scope.TreatmentsRead);
    }

    private ConnectedAppsController CreateController()
    {
        _deviceService
            .Setup(s => s.GetDeviceCountsByGrantAsync(
                It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, int>());

        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _callerSubjectId,
        };

        return new ConnectedAppsController(
            _grantService.Object,
            Mock.Of<IOAuthTokenService>(),
            _deviceService.Object,
            NullLogger<ConnectedAppsController>.Instance
        )
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
