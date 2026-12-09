using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.Core.Contracts.Connectors;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>
/// A connector with nothing stored answers 404, and the settings form opens with defaults on a 404
/// only if the web app sees one. The generated client throws a declared error body as it is, and the
/// remote function forwards a 404 only when that body carries <c>status</c> itself
/// (<c>src/Web/remote-codegen.config.ts</c>), so each not-found here is a problem with its status.
/// </summary>
[Trait("Category", "Unit")]
public class ConfigurationControllerNotFoundTests
{
    private const string Connector = "carelink";

    private readonly Mock<IConnectorConfigurationService> _configService = new();

    private ConfigurationController BuildController() =>
        new(_configService.Object, Mock.Of<IConnectorConfigurationGuard>(), NullLogger<ConfigurationController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    [Fact]
    public async Task GetConfiguration_NothingStored_AnswersANotFoundTheWebAppCanRead()
    {
        _configService
            .Setup(s => s.GetStoredAsync(Connector, It.IsAny<CancellationToken>()))
            .ReturnsAsync((StoredConnectorConfiguration?)null);

        var result = await BuildController().GetConfiguration(Connector, CancellationToken.None);

        StatusInBody(result.Result).Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task DeleteConfiguration_NothingStored_AnswersANotFoundTheWebAppCanRead()
    {
        _configService
            .Setup(s => s.DeleteConfigurationAsync(Connector, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await BuildController().DeleteConfiguration(Connector, CancellationToken.None);

        StatusInBody(result).Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task SaveConfiguration_UnknownConnector_AnswersANotFoundTheWebAppCanRead()
    {
        _configService
            .Setup(s => s.GetBoundKeysAsync("nope", It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyDictionary<string, Type>?)null);

        var result = await BuildController().SaveConfiguration(
            "nope", JsonDocument.Parse("{}"), CancellationToken.None);

        StatusInBody(result.Result).Should().Be(StatusCodes.Status404NotFound);
    }

    /// <summary>The <c>status</c> the response body carries, as the web app's client reads it.</summary>
    private static int? StatusInBody(IActionResult? result)
    {
        var body = result.Should().BeAssignableTo<ObjectResult>().Subject.Value;
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(body, JsonSerializerOptions.Web));
        return json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("status", out var status)
            && status.ValueKind == JsonValueKind.Number
                ? status.GetInt32()
                : null;
    }
}
