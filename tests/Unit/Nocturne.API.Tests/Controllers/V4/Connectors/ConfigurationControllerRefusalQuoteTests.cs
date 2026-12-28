using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.API.Tests.Services.Connectors;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

[Trait("Category", "Unit")]
public class ConfigurationControllerRefusalQuoteTests
{
    private static readonly string Cut = new string('c', 61) + "...";

    private readonly Mock<IConnectorConfigurationService> _configService = new();
    private readonly ConfigurationController _controller;

    public ConfigurationControllerRefusalQuoteTests()
    {
        _controller = new ConfigurationController(
            _configService.Object, Mock.Of<IConnectorConfigurationGuard>(), NullLogger<ConfigurationController>.Instance)
        {
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static ProblemDetails Problem(ObjectResult result) =>
        result.Value.Should().BeOfType<ProblemDetails>().Subject;

    [Fact]
    public async Task ALongUnknownConnector_IsQuotedCutToTheBoundInTheNotFound()
    {
        var result = await _controller.GetConfiguration(new string('c', 500), CancellationToken.None);

        var problem = Problem(result.Result.Should().BeOfType<ObjectResult>().Subject);
        problem.Detail.Should().Be($"No configuration found for connector '{Cut}'");
        problem.Title.Should().Be("Not Found");
    }

    [Fact]
    public async Task AConnectorWithNoEffectiveConfiguration_IsNamedIn503()
    {
        _configService.Setup(c => c.GetEffectiveConfigurationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Dictionary<string, object?>?)null);

        var result = await _controller.GetEffectiveConfiguration("Dexcom", CancellationToken.None);

        var refused = result.Result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        JsonSerializer.Serialize(refused.Value).Should().Be("""{"message":"Connector \u0027Dexcom\u0027 is not available or not running"}""");
    }

    [Fact]
    public async Task SavingALongUnknownConnector_IsQuotedCutToTheBoundInTheNotFound()
    {
        using var body = JsonDocument.Parse("{}");

        var result = await _controller.SaveConfiguration(new string('c', 500), body, approvedOrigins: null, CancellationToken.None);

        var problem = Problem(result.Result.Should().BeOfType<ObjectResult>().Subject);
        problem.Detail.Should().Be($"'{Cut}' is not a connector");
        problem.Title.Should().Be("Not Found");
    }

    [Fact]
    public async Task DeletingALongUnknownConnector_IsQuotedCutToTheBoundInTheNotFound()
    {
        var result = await _controller.DeleteConfiguration(new string('c', 500), NoUnreadRecords.Instance, CancellationToken.None);

        var problem = Problem(result.Should().BeOfType<ObjectResult>().Subject);
        problem.Detail.Should().Be($"No configuration found for connector '{Cut}'");
        problem.Title.Should().Be("Not Found");
    }
}
