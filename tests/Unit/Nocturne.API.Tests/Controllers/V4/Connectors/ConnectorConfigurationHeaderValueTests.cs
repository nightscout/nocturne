using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>
/// A setting a connector sends in a request header, the remote Nocturne access token, is saved
/// without the whitespace around it, and only when a header carries what remains, through either
/// document that can hold it.
/// </summary>
public class ConnectorConfigurationHeaderValueTests
{
    private const string PrintableAscii =
        " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";

    private const string Refusal =
        "This value has a character that Nocturne cannot send. "
        + "Use only the letters A to Z, digits, spaces and the symbols on a US keyboard. Remove tabs and line breaks.";

    private readonly Mock<IConnectorConfigurationService> _configService = new();
    private readonly ListLogger<ConfigurationController> _logger = new();

    public static TheoryData<string> ValuesNoHeaderCarries => new()
    {
        "test\r\ntoken",
        "test\rtoken",
        "test\ntoken",
        "test\0token",
        "test\ttoken",
        "test\u007ftoken",
        "test-töken",
        " test\r\ntoken\n",
    };

    public static TheoryData<string> TokensInWhitespace => new()
    {
        "direct-grant-token\n",
        "direct-grant-token\r\n",
        "direct-grant-token\t",
        "direct-grant-token ",
        " \t\r\ndirect-grant-token",
    };

    [Theory]
    [MemberData(nameof(ValuesNoHeaderCarries))]
    public async Task SaveSecrets_RemoteAccessTokenNoHeaderCarries_IsRefusedForThatFieldAndNotSaved(string accessToken)
    {
        var result = await Controller().SaveSecrets(
            "NocturneRemote",
            new Dictionary<string, string> { ["accessToken"] = accessToken },
            CancellationToken.None);

        ShouldRefuse(result, "accessToken", accessToken);
        _configService.Verify(s => s.SaveSecretsAsync(
            It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<string?>(),
            It.IsAny<ConnectorSecretSaver?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("direct-grant-token")]
    [InlineData("a" + PrintableAscii + "z")]
    public async Task SaveSecrets_RemoteAccessTokenAHeaderCarries_IsSavedAsGiven(string accessToken)
    {
        var result = await Controller().SaveSecrets(
            "NocturneRemote",
            new Dictionary<string, string> { ["accessToken"] = accessToken },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        ShouldSaveSecret("accessToken", accessToken);
    }

    [Theory]
    [MemberData(nameof(TokensInWhitespace))]
    public async Task SaveSecrets_RemoteAccessTokenInWhitespace_IsSavedBare(string accessToken)
    {
        var result = await Controller().SaveSecrets(
            "NocturneRemote",
            new Dictionary<string, string> { ["accessToken"] = accessToken },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        ShouldSaveSecret("accessToken", "direct-grant-token");
    }

    /// <summary>
    /// The user ID comes from MyFitnessPal's token answer, which the connector checks before it
    /// stores one, so a save holds it to nothing.
    /// </summary>
    [Fact]
    public async Task SaveSecrets_MyFitnessPalUserId_IsSavedAsGiven()
    {
        var result = await Controller().SaveSecrets(
            "MyFitnessPal",
            new Dictionary<string, string> { ["password"] = "secret", ["userId"] = "12\r\n34" },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        ShouldSaveSecret("userId", "12\r\n34");
    }

    /// <summary>A password goes in a request body, so the rule does not hold it.</summary>
    [Fact]
    public async Task SaveSecrets_SettingThatIsNotSentInAHeader_IsSavedAsGiven()
    {
        var result = await Controller().SaveSecrets(
            "MyFitnessPal",
            new Dictionary<string, string> { ["password"] = " päss\twörd\n" },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        ShouldSaveSecret("password", " päss\twörd\n");
    }

    [Fact]
    public async Task SaveSecrets_NameOfNoConnector_RefusesNoField()
    {
        var result = await Controller().SaveSecrets(
            "no-such-connector",
            new Dictionary<string, string> { ["accessToken"] = "test\r\ntoken" },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Theory]
    [MemberData(nameof(ValuesNoHeaderCarries))]
    public async Task SaveConfiguration_RemoteAccessTokenNoHeaderCarries_IsRefusedForThatFieldAndNotSaved(string accessToken)
    {
        var result = await SaveRemoteConfigurationAsync(accessToken);

        ShouldRefuse(result.Result, "accessToken", accessToken);
        _configService.Verify(s => s.SaveConfigurationAsync(
            It.IsAny<string>(), It.IsAny<JsonDocument>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<UnreadableAddress>?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [MemberData(nameof(TokensInWhitespace))]
    public async Task SaveConfiguration_RemoteAccessTokenInWhitespace_IsSavedBare(string accessToken)
    {
        var result = await SaveRemoteConfigurationAsync(accessToken);

        result.Result.Should().BeOfType<OkObjectResult>();
        _configService.Verify(s => s.SaveConfigurationAsync(
            "NocturneRemote",
            It.Is<JsonDocument>(saved =>
                saved.RootElement.GetProperty("accessToken").GetString() == "direct-grant-token"
                && saved.RootElement.GetProperty("url").GetString() == "https://remote.example"),
            It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<UnreadableAddress>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private void ShouldRefuse(IActionResult? result, string field, string value)
    {
        var problem = result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeOfType<ValidationProblemDetails>().Subject;

        problem.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            KeyValuePair.Create(field, new[] { Refusal }));
        _logger.Text.Should().NotContain(text => text.Contains(value));
    }

    private void ShouldSaveSecret(string key, string saved) =>
        _configService.Verify(s => s.SaveSecretsAsync(
            It.IsAny<string>(),
            It.Is<Dictionary<string, string>>(secrets => secrets[key] == saved),
            It.IsAny<string?>(), It.IsAny<ConnectorSecretSaver?>(), It.IsAny<CancellationToken>()), Times.Once);

    private async Task<ActionResult<ConnectorConfigurationResponse>> SaveRemoteConfigurationAsync(string accessToken)
    {
        const string connector = "NocturneRemote";

        _configService
            .Setup(s => s.GetBoundKeysAsync(connector, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ConnectorConfigurationBinder.BoundKeyTypes(typeof(NocturneRemoteConnectorConfiguration)));
        _configService
            .Setup(s => s.GetUnreadableAddressesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _configService
            .Setup(s => s.GetSchemaAsync(connector, It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonDocument.Parse("{}"));
        _configService
            .Setup(s => s.SaveConfigurationAsync(
                connector, It.IsAny<JsonDocument>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<UnreadableAddress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = connector,
                Configuration = JsonDocument.Parse("{}"),
            });

        var configuration = JsonDocument.Parse(JsonSerializer.Serialize(
            new Dictionary<string, object> { ["url"] = "https://remote.example", ["accessToken"] = accessToken }));

        return await Controller().SaveConfiguration(connector, configuration, CancellationToken.None);
    }

    private ConfigurationController Controller()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = Guid.CreateVersion7(),
        };
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string> { Scope.FullAccess };

        return new ConfigurationController(_configService.Object, _logger)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
