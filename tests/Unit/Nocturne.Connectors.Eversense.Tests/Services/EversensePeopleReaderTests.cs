using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Connectors.Eversense.Configurations;
using Nocturne.Connectors.Eversense.Services;
using Xunit;

namespace Nocturne.Connectors.Eversense.Tests.Services;

public class EversensePeopleReaderTests
{
    [Fact]
    public async Task ReadAsync_NamesEachPersonByTheEmailAddressTheConfigurationTakes()
    {
        var result = await ReadAsync(FakeHttpHandler.Json(
            """
            [{"userName":"one@example.com","firstName":"Ada","lastName":"One","UserID":7,"CurrentGlucose":120},
             {"userName":"two@example.com"},
             {"firstName":"No","lastName":"Address"}]
            """));

        result.People!.Select(p => (p.Id, p.Name)).Should().Equal(("one@example.com", "Ada One"), ("two@example.com", null));
        result.People!.Select(p => string.Join(',', p.OtherNames)).Should().Equal("7", "");
    }

    [Fact]
    public async Task ReadAsync_AnAccountThatFollowsNobody_IsAnEmptyList()
    {
        var result = await ReadAsync(FakeHttpHandler.Json("[]"));

        result.People.Should().BeEmpty();
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task ReadAsync_ARefusedRead_IsAFailure()
    {
        var result = await ReadAsync(FakeHttpHandler.Status(HttpStatusCode.Unauthorized));

        result.People.Should().BeNull();
        result.Reason.Should().Be(ConnectorSyncReason.AccessRefused);
    }

    private static async Task<ConnectorPeopleResult> ReadAsync(HttpResponseMessage list)
    {
        var eversense = new FakeHttpHandler()
            .On(EversenseConstants.Endpoints.Token, FakeHttpHandler.Json("""{"access_token":"token-1","expires_in":3600}"""))
            .On(EversenseConstants.Endpoints.GetFollowingPatientList, list);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IRetryDelayStrategy>());
        services.AddSingleton<ITenantAccessor>(ResolvedTenant.Accessor());
        var store = new Mock<IConnectorConfigurationService>(MockBehavior.Strict);
        store.Setup(s => s.LeavesOutInstanceSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        services.AddKeyedSingleton(ConnectorServiceKeys.Configuration, store.Object);
        new EversenseConnectorInstaller().Install(services, new ConfigurationBuilder().Build());
        // The link-local guard resolves the real host names; the fake answers in its place.
        services.AddHttpClient(CredentialVerificationTokenProvider<EversenseAuthTokenProvider>.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => eversense)
            .ConfigureAdditionalHttpMessageHandlers((handlers, _) =>
                handlers.Remove(handlers.Single(h => h is LinkLocalGuardHandler)));

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetServices<IConnectorPeopleReader>().Should().ContainSingle().Subject;
        reader.ConnectorId.Should().Be("eversense");
        return await reader.ReadAsync(
            JsonDocument.Parse("""{"username":"follower@example.com","server":"OUS"}"""),
            new() { ["password"] = "typed" }, [], CancellationToken.None);
    }
}
