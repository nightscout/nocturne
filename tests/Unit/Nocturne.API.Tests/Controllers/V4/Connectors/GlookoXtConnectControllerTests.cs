using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

[Trait("Category", "Unit")]
public sealed class GlookoXtConnectControllerTests
{
    private const string Token = "a.b.c";

    private readonly FakeHttpHandler _vendor = new();
    private readonly Mock<IConnectorConfigurationService> _config = new();
    private readonly Dictionary<string, string> _secrets = [];
    private JsonElement? _settings;

    public GlookoXtConnectControllerTests()
    {
        _config.Setup(c => c.SaveSecretsAsync(
                "GlookoXt", It.IsAny<Dictionary<string, string>>(), It.IsAny<string?>(), It.IsAny<ConnectorSecretSaver?>(),
                It.IsAny<CancellationToken>()))
            .Callback((string _, Dictionary<string, string> secrets, string? _, ConnectorSecretSaver? _, CancellationToken _) =>
            {
                foreach (var (key, value) in secrets) _secrets[key] = value;
            });
        _config.Setup(c => c.SaveConfigurationAsync(
                "GlookoXt", It.IsAny<JsonDocument>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<UnreadableAddress>?>(),
                It.IsAny<CancellationToken>()))
            .Callback((string _, JsonDocument saved, string? _, IReadOnlyCollection<UnreadableAddress>? _, CancellationToken _) =>
                _settings = saved.RootElement.Clone());
    }

    private GlookoXtConnectController Controller(bool turnedOn = true)
    {
        var services = new ServiceCollection();
        if (turnedOn)
            services.AddSingleton(new GlookoXtLoginClient(new HttpClient(_vendor), NullLogger<GlookoXtLoginClient>.Instance));
        return new GlookoXtConnectController(
            _config.Object, services.BuildServiceProvider(), NullLogger<GlookoXtConnectController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = TestRequestServices.Build(clamped: false) },
            },
        };
    }

    private static Task<ActionResult<GlookoXtConnectCompleteResponse>> Complete(GlookoXtConnectController controller) =>
        controller.Complete(new GlookoXtCompleteRequest { Email = " p@example.com ", Code = "1234" }, CancellationToken.None);

    [Fact]
    public async Task ACodeThatIsAccepted_StoresTheTokenAsASecret_AndTheEmailBesideTheOtherSettings()
    {
        _vendor.On(GlookoXtConstants.Endpoints.CodeAuth, FakeHttpHandler.Json($$"""{"token":"{{Token}}"}"""));
        _config.Setup(c => c.GetConfigurationAsync("GlookoXt", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                Configuration = JsonDocument.Parse("""{"syncFood":false,"email":"old@example.com"}"""),
            });

        var answer = await Complete(Controller());

        _secrets.Should().Equal(new Dictionary<string, string> { ["accessToken"] = Token });
        _settings!.Value.GetProperty("syncFood").GetBoolean().Should().BeFalse();
        _settings.Value.GetProperty("email").GetString().Should().Be("p@example.com");
        _settings.Value.GetRawText().Should().NotContain(Token);
        JsonSerializer.Serialize(answer.Result.Should().BeOfType<OkObjectResult>().Which.Value).Should().NotContain(Token);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"error":"WRONG_CODE"}""", StatusCodes.Status400BadRequest)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", StatusCodes.Status503ServiceUnavailable)]
    public async Task ACodeThatIsNotAccepted_StoresNothing(HttpStatusCode status, string body, int expected)
    {
        _vendor.On(GlookoXtConstants.Endpoints.CodeAuth, FakeHttpHandler.Json(body, status));

        (await Complete(Controller())).Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(expected);

        _secrets.Should().BeEmpty();
        _settings.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"success":"OK"}""", StatusCodes.Status204NoContent)]
    [InlineData("""{"error":"WRONG_PASSWORD"}""", StatusCodes.Status400BadRequest)]
    public async Task ThePasswordStep_StoresNothing(string body, int expected)
    {
        _vendor.On(GlookoXtConstants.Endpoints.PatientLogin, FakeHttpHandler.Json(body));

        var answer = await Controller().RequestCode(
            new GlookoXtRequestCodeRequest { Email = "p@example.com", Password = "secret" }, CancellationToken.None);

        (answer is ObjectResult problem ? problem.StatusCode : ((StatusCodeResult)answer).StatusCode).Should().Be(expected);
        _config.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AConnectorThatTheServerHasTurnedOff_IsUnavailable()
    {
        (await Complete(Controller(turnedOn: false))).Result.Should().BeAssignableTo<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }
}
