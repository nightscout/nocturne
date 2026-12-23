using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Platform;

/// <summary>
/// The addresses the services endpoints hand to an uploader name the site the request reached: the
/// apex on the sole site of a single-site install, the site's own host otherwise.
/// </summary>
[Trait("Category", "Unit")]
public class ServicesControllerSiteOriginTests
{
    private const string BaseDomain = "nocturne.test";

    private readonly Mock<IDataSourceService> _dataSources = new();

    private ServicesController Controller(string host, string slug)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddBaseDomain(BaseDomain).BuildServiceProvider(),
        };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.SetTenantContext(new TenantContext(Guid.NewGuid(), slug, slug, true, false));

        _dataSources.Setup(d => d.GetUploaderApps()).Returns([new UploaderApp { Id = "xdrip" }, new UploaderApp { Id = DataSources.Rockit }]);

        return new ServicesController(
            _dataSources.Object,
            Mock.Of<IConnectionService>(),
            Mock.Of<IConnectorHealthService>(),
            Mock.Of<IConnectorSyncService>(),
            Mock.Of<ILogger<ServicesController>>())
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    [Theory]
    [InlineData("nocturne.test", "default", "https://nocturne.test")]
    [InlineData("rhys.nocturne.test", "rhys", "https://rhys.nocturne.test")]
    public void TheUploaderSetupNamesTheSiteTheRequestReached(string host, string slug, string origin)
    {
        var setup = ((OkObjectResult)Controller(host, slug).GetUploaderSetup("xdrip").Result!)
            .Value.Should().BeOfType<UploaderSetupResponse>().Subject;

        setup.BaseUrl.Should().Be(origin);
        setup.ConnectUrl.Should().Be($"xdrip://connect/nocturne?url={Uri.EscapeDataString(origin)}");
    }

    [Theory]
    [InlineData("nocturne.test", "default", "https://nocturne.test")]
    [InlineData("rhys.nocturne.test", "rhys", "https://rhys.nocturne.test")]
    public void RockitIsGivenTheConnectPageOfTheSiteTheRequestReached(string host, string slug, string origin)
    {
        var setup = ((OkObjectResult)Controller(host, slug).GetUploaderSetup(DataSources.Rockit).Result!)
            .Value.Should().BeOfType<UploaderSetupResponse>().Subject;

        setup.ConnectUrl.Should().Be($"{origin}/connect/rockit");
    }

    [Theory]
    [InlineData("nocturne.test", "default", "https://nocturne.test")]
    [InlineData("rhys.nocturne.test", "rhys", "https://rhys.nocturne.test")]
    public void TheApiInfoNamesTheSiteTheRequestReached(string host, string slug, string origin)
    {
        var info = ((OkObjectResult)Controller(host, slug).GetApiInfo().Result!)
            .Value.Should().BeOfType<ApiEndpointInfo>().Subject;

        info.BaseUrl.Should().Be(origin);
    }

    [Theory]
    [InlineData("nocturne.test", "default", "https://nocturne.test")]
    [InlineData("rhys.nocturne.test", "rhys", "https://rhys.nocturne.test")]
    public async Task TheServicesOverviewIsBuiltOnTheSiteTheRequestReached(string host, string slug, string origin)
    {
        _dataSources
            .Setup(d => d.GetServicesOverviewAsync(origin, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServicesOverview());

        var result = await Controller(host, slug).GetServicesOverview();

        result.Result.Should().BeOfType<OkObjectResult>();
        _dataSources.Verify(
            d => d.GetServicesOverviewAsync(origin, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void ThePublicShareHostNamesTheSiteItShares()
    {
        var controller = Controller("tok.share.nocturne.test", "default");

        ((UploaderSetupResponse)((OkObjectResult)controller.GetUploaderSetup("xdrip").Result!).Value!)
            .BaseUrl.Should().Be("https://default.nocturne.test");
        ((ApiEndpointInfo)((OkObjectResult)controller.GetApiInfo().Result!).Value!)
            .BaseUrl.Should().Be("https://default.nocturne.test");
    }
}
