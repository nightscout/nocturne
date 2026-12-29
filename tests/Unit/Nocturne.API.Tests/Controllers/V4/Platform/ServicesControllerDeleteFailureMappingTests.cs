using Nocturne.API.Authorization;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Extensions;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Oura.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Platform;

/// <summary>
/// The delete endpoints distinguish "no such source" (404) from "the delete failed" (500) by
/// <see cref="DataSourceDeleteResult.ErrorCode"/>, so the mapping survives any rewording of the
/// human-readable <see cref="DataSourceDeleteResult.Error"/> message. A 404 answers with the
/// RFC-7807 body the sibling GET lookups and the generated client's 404 branch both expect, not
/// with the domain result.
/// </summary>
[Trait("Category", "Unit")]
public class ServicesControllerDeleteFailureMappingTests
{
    private const string DataSourceId = "ds-8ba3c03d";
    private const string ConnectorId = "dexcom";

    private readonly Mock<IDataSourceService> _dataSourceService = new();

    private ServicesController CreateController() =>
        new(
            _dataSourceService.Object,
            Mock.Of<IConnectionService>(),
            Mock.Of<IConnectorHealthService>(),
            Mock.Of<IConnectorSyncService>(),
            Mock.Of<ILogger<ServicesController>>())
        {
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };

    [Fact]
    public async Task DeleteDataSourceData_MissingSource_Returns404_WhateverTheMessageSays()
    {
        _dataSourceService
            .Setup(s => s.DeleteDataSourceDataAsync(DataSourceId, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DataSourceDeleteResult.Failed(
                DataSourceId,
                DataSourceDeleteError.NotFound,
                "No data source matches that identifier"));

        var response = await CreateController().DeleteDataSourceData(DataSourceId, cancellationToken: CancellationToken.None);

        var problem = response.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(404);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Contain(DataSourceId);
    }

    [Fact]
    public async Task DeleteDataSourceData_DeleteFailure_Returns500_EvenWhenTheMessageMentionsNotFound()
    {
        _dataSourceService
            .Setup(s => s.DeleteDataSourceDataAsync(DataSourceId, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DataSourceDeleteResult.Failed(
                DataSourceId,
                DataSourceDeleteError.DeleteFailed,
                "relation \"boluses\" not found"));

        var response = await CreateController().DeleteDataSourceData(DataSourceId, cancellationToken: CancellationToken.None);

        var failure = response.Result.Should().BeOfType<ObjectResult>().Subject;
        failure.StatusCode.Should().Be(500);
        failure.Value.Should().BeOfType<DataSourceDeleteResult>();
    }

    [Fact]
    public async Task DeleteConnectorData_MissingConnector_Returns404_WhateverTheMessageSays()
    {
        _dataSourceService
            .Setup(s => s.DeleteConnectorDataAsync(ConnectorId, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DataSourceDeleteResult.Failed(
                ConnectorId,
                DataSourceDeleteError.NotFound,
                "No connector matches that identifier"));

        var response = await CreateController().DeleteConnectorData(ConnectorId, cancellationToken: CancellationToken.None);

        var problem = response.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(404);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Contain(ConnectorId);
    }

    [Fact]
    public async Task DeleteConnectorData_DeleteFailure_Returns500_EvenWhenTheMessageMentionsNotFound()
    {
        _dataSourceService
            .Setup(s => s.DeleteConnectorDataAsync(ConnectorId, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DataSourceDeleteResult.Failed(
                ConnectorId,
                DataSourceDeleteError.DeleteFailed,
                "sync cursor not found while purging"));

        var response = await CreateController().DeleteConnectorData(ConnectorId, cancellationToken: CancellationToken.None);

        var failure = response.Result.Should().BeOfType<ObjectResult>().Subject;
        failure.StatusCode.Should().Be(500);
        failure.Value.Should().BeOfType<DataSourceDeleteResult>();
    }

    [Theory]
    [InlineData(ConnectorId, "sync_running")]
    [InlineData(OuraConnectorConfiguration.Name, "import_running")]
    public async Task DeleteConnectorData_SyncRunning_Returns409_WithACodeForWhatIsRunning(string connector, string code)
    {
        _ = typeof(OuraConnectorConfiguration);
        _dataSourceService
            .Setup(s => s.DeleteConnectorDataAsync(connector, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DataSourceDeleteResult.Failed(
                connector,
                DataSourceDeleteError.SyncRunning,
                "A sync is running"));

        var response = await CreateController().DeleteConnectorData(connector, cancellationToken: CancellationToken.None);

        var conflict = response.Result.Should().BeOfType<ObjectResult>().Subject;
        conflict.StatusCode.Should().Be(409);
        conflict.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions.Should().Contain(ProblemCodeExtensions.CodeExtension, code);
    }

    [Theory]
    [InlineData(ConnectorId, "sync_running")]
    [InlineData(OuraConnectorConfiguration.Name, "import_running")]
    public async Task DeleteDataSourceData_SyncRunning_Returns409_WithACodeForWhatIsRunning(string connector, string code)
    {
        _ = typeof(OuraConnectorConfiguration);
        _dataSourceService
            .Setup(s => s.DeleteDataSourceDataAsync("ds-1", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DataSourceDeleteResult.Failed(
                connector, DataSourceDeleteError.SyncRunning, "A delete is running"));

        var response = await CreateController().DeleteDataSourceData("ds-1", cancellationToken: CancellationToken.None);

        var conflict = response.Result.Should().BeOfType<ObjectResult>().Subject;
        conflict.StatusCode.Should().Be(409);
        conflict.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions.Should().Contain(ProblemCodeExtensions.CodeExtension, code);
    }

    [Fact]
    public void ListingConnectionsIsRefusedToADelegatedCredential()
    {
        typeof(ServicesController).GetMethod(nameof(ServicesController.GetConnections))!
            .GetCustomAttributes(typeof(RequireInteractiveSessionAttribute), inherit: false)
            .Should().ContainSingle();
    }
}
