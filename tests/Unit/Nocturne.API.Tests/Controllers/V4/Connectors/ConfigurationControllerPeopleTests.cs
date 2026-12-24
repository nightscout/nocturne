using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Extensions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>
/// The people a connector's account follows: who may ask, what reaches the connector, and which
/// connectors offer the list.
/// </summary>
public class ConfigurationControllerPeopleTests
{
    private readonly Mock<IConnectorConfigurationService> _configService = new(MockBehavior.Strict);
    private readonly Mock<IConnectorPeopleReader> _reader = new(MockBehavior.Strict);

    public ConfigurationControllerPeopleTests()
    {
        _reader.SetupGet(r => r.ConnectorId).Returns("librelinkup");
        _configService
            .Setup(s => s.GetBoundKeysAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Type> { ["username"] = typeof(string) });
        _configService
            .Setup(s => s.GetSchemaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonDocument.Parse("""{"properties":{"username":{"type":"string"}}}"""));
    }

    private Task<ActionResult<ConnectorPeopleResult>> GetPeople(string connector, VerifyConnectorCredentialsRequest request) =>
        new ConfigurationController(
                _configService.Object, Mock.Of<IConnectorConfigurationGuard>(), NullLogger<ConfigurationController>.Instance)
            .GetPeople(connector, request, [_reader.Object], CancellationToken.None);

    [Fact]
    public async Task GetPeople_PassesTheFormToTheConnectorsReader()
    {
        var people = ConnectorPeopleResult.Of([new ConnectorPerson { Id = "patient-1", Name = "A" }]);
        var request = new VerifyConnectorCredentialsRequest
        {
            Configuration = JsonDocument.Parse("""{"username":"user@example.com"}"""),
            StoredSecrets = ["password"],
        };
        _reader.Setup(r => r.ReadAsync(
                request.Configuration, It.Is<Dictionary<string, string>>(s => s.Count == 0),
                request.StoredSecrets, It.IsAny<CancellationToken>()))
            .ReturnsAsync(people);

        var result = await GetPeople("LibreLinkUp", request);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(people);
    }

    [Fact]
    public async Task GetPeople_AConnectorThatListsNobody_SaysSo()
    {
        var result = await GetPeople("dexcom", new VerifyConnectorCredentialsRequest());

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ConnectorPeopleResult>().Which.Supported.Should().BeFalse();
    }

    [Fact]
    public async Task GetPeople_AnUnknownConnector_IsNotFound()
    {
        var result = await GetPeople("nothing", new VerifyConnectorCredentialsRequest());

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetPeople_AValueTheSchemaRefuses_SignsInNowhere()
    {
        var result = await GetPeople("librelinkup", new VerifyConnectorCredentialsRequest
        {
            Configuration = JsonDocument.Parse("""{"isActive":true}"""),
            Secrets = new Dictionary<string, string> { ["password"] = "typed" },
        });

        // The strict reader fails the test when it is asked.
        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    /// <summary>The names are other people's, so only a caller who can change the connector gets them.</summary>
    [Fact]
    public void GetPeople_NeedsTheScopeThatChangesAConnector_AndIsRateLimited()
    {
        var method = typeof(ConfigurationController).GetMethod(nameof(ConfigurationController.GetPeople))!;

        method.GetCustomAttribute<AllowAnonymousAttribute>().Should().BeNull();
        method.GetCustomAttribute<RequireScopeAttribute>()!.RequiredScopes.Should().Equal(Scope.ConnectorsReadWrite);
        method.GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName
            .Should().Be(ServiceRegistrationExtensions.ConnectorVerifyRateLimitPolicy);
    }

    [Fact]
    public void ThePropertiesThatOfferAList_AreThoseOfTheConnectorsThatHaveAReader()
    {
        var services = new ServiceCollection();
        services.AddConnectors(new ConfigurationBuilder().Build());
        var readers = services
            .Where(d => d.ServiceType == typeof(IConnectorPeopleReader))
            .Select(d => ConfigurationOf(d.ImplementationType!))
            .ToList();

        var offering = ConnectorAssemblies.Load()
            .SelectMany(assembly => assembly.LoadableTypes())
            .Where(type => type.GetProperties()
                .Any(p => p.GetCustomAttribute<ConnectorPropertyAttribute>()?.ListsPeople == true));

        readers.Should().HaveCount(2).And.BeEquivalentTo(offering);
    }

    private static Type ConfigurationOf(Type reader) => reader.BaseType!.GetGenericArguments()[0];
}
