using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>A save that has to approve an address is refused whole until the request names that address.</summary>
[Trait("Category", "Unit")]
public class ConnectorConfigurationApprovalTests
{
    private const string Home = "http://192.168.1.20:1337";
    private const string Other = "http://10.0.0.5";

    private readonly Mock<IConnectorConfigurationService> _service = new();
    private readonly List<IReadOnlyCollection<string>?> _saves = [];

    public ConnectorConfigurationApprovalTests()
    {
        _ = typeof(NightscoutConnectorConfiguration);
        _service.Setup(s => s.GetSchemaAsync("nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonDocument.Parse("{}"));
        _service.Setup(s => s.SaveConfigurationAsync(
                "nightscout", It.IsAny<JsonDocument>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<UnreadableAddress>?>(),
                It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
            .Callback<string, JsonDocument, string?, IReadOnlyCollection<UnreadableAddress>?, IReadOnlyCollection<string>?, CancellationToken>(
                (_, _, _, _, approved, _) => _saves.Add(approved))
            .ReturnsAsync(new StoredConnectorConfiguration(new ConnectorConfigurationResponse { ConnectorName = "nightscout" }, [], false));
    }

    private void ToApprove(params string[] origins) =>
        _service.Setup(s => s.GetOriginsToApproveAsync(
                "nightscout", It.IsAny<JsonDocument>(), It.IsAny<StoredConnectorConfiguration?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(origins);

    private async Task<ActionResult?> SaveAsync(params string[]? approvedOrigins)
    {
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, IsPlatformAdmin = true, AuthType = AuthType.SessionCookie };
        http.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string> { Scope.TenantSettings };
        var controller = new ConfigurationController(
            _service.Object, Mock.Of<IConnectorConfigurationGuard>(), NullLogger<ConfigurationController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
        return (await controller.SaveConfiguration(
            "nightscout", JsonDocument.Parse(JsonSerializer.Serialize(new { url = Home })), approvedOrigins, CancellationToken.None)).Result;
    }

    private void ShouldAskFor(ActionResult? result, params string[] origins)
    {
        var refused = result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var problem = refused.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions["code"].Should().Be("private_address_not_approved");
        problem.Extensions["origins"].Should().BeEquivalentTo(origins);
        problem.Detail.Should().ContainAll(origins);
        _saves.Should().BeEmpty();
    }

    [Fact]
    public async Task A_client_that_does_not_name_the_address_is_refused_and_nothing_is_saved()
    {
        ToApprove(Home);

        ShouldAskFor(await SaveAsync(null), Home);
    }

    [Fact]
    public async Task Only_the_addresses_that_the_request_leaves_out_are_asked_for()
    {
        ToApprove(Home, Other);

        ShouldAskFor(await SaveAsync(Home), Other);
    }

    [Theory]
    [InlineData(Home)]
    [InlineData(Home + "/")]
    public async Task A_request_that_names_the_address_is_saved_with_the_approval(string named)
    {
        ToApprove(Home);

        (await SaveAsync(named)).Should().BeOfType<OkObjectResult>();

        _saves.Should().ContainSingle().Which.Should().Equal(named);
    }

    [Fact]
    public async Task A_save_with_nothing_to_approve_needs_no_field()
    {
        (await SaveAsync(null)).Should().BeOfType<OkObjectResult>();

        _saves.Should().ContainSingle().Which.Should().BeNullOrEmpty();
    }
}
