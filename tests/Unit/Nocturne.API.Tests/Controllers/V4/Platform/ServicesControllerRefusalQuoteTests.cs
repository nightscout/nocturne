using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Platform;

[Trait("Category", "Unit")]
public class ServicesControllerRefusalQuoteTests
{
    private static readonly string Cut = new string('d', 61) + "...";
    private static readonly string Long = new string('d', 500);

    private readonly Mock<IDataSourceService> _dataSources = new();
    private readonly ServicesController _controller;

    public ServicesControllerRefusalQuoteTests()
    {
        _controller = new ServicesController(
            _dataSources.Object,
            Mock.Of<IConnectionService>(),
            Mock.Of<IConnectorHealthService>(),
            Mock.Of<IConnectorSyncService>(),
            Mock.Of<ILogger<ServicesController>>())
        {
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static void ShouldBeNotFound(ActionResult? result, string detail)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be(detail);
        problem.Title.Should().Be("Not Found");
        problem.Status.Should().Be(404);
    }

    [Fact]
    public async Task ALongUnknownDataSource_IsQuotedCutToTheBoundInTheNotFound()
    {
        var result = await _controller.GetDataSource(Long);

        ShouldBeNotFound(result.Result, $"Data source not found: {Cut}");
    }

    [Fact]
    public async Task ALongUnknownConnectorForItsCapabilities_IsQuotedCutToTheBoundInTheNotFound()
    {
        var result = await _controller.GetConnectorCapabilities(Long);

        ShouldBeNotFound(result.Result, $"Connector not found: {Cut}");
    }

    [Fact]
    public void ALongUnknownUploader_IsQuotedCutToTheBoundInTheNotFound()
    {
        _dataSources.Setup(d => d.GetUploaderApps()).Returns([]);

        var result = _controller.GetUploaderSetup(Long);

        ShouldBeNotFound(result.Result, $"Uploader app not found: {Cut}");
    }

    [Fact]
    public async Task DeletingALongUnknownDataSource_IsQuotedCutToTheBoundInTheNotFound()
    {
        _dataSources.Setup(d => d.DeleteDataSourceDataAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DataSourceDeleteResult.Failed(Long, DataSourceDeleteError.NotFound, "missing"));

        var result = await _controller.DeleteDataSourceData(Long);

        ShouldBeNotFound(result.Result, $"Data source not found: {Cut}");
    }

    [Fact]
    public async Task DeletingALongUnknownConnector_IsQuotedCutToTheBoundInTheNotFound()
    {
        _dataSources.Setup(d => d.DeleteConnectorDataAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DataSourceDeleteResult.Failed(Long, DataSourceDeleteError.NotFound, "missing"));

        var result = await _controller.DeleteConnectorData(Long);

        ShouldBeNotFound(result.Result, $"Connector not found: {Cut}");
    }

    [Fact]
    public async Task ALongUnknownConnectorForItsSyncStatus_IsQuotedCutToTheBoundInTheNotFound()
    {
        var result = await _controller.GetConnectorSyncStatus(Long);

        ShouldBeNotFound(result.Result, $"Unknown connector '{Cut}'");
    }
}
