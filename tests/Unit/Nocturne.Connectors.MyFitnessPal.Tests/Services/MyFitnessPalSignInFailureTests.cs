using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Connectors.MyFitnessPal.Services;
using Nocturne.Core.Contracts.Connectors;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.MyFitnessPal.Tests.Services;

/// <summary>
///     What a MyFitnessPal sync that could not sign in tells the tenant. The token provider is the only
///     place that saw why, so its classification has to reach the result: a source that never
///     answered has no credential to fix.
/// </summary>
public class MyFitnessPalSignInFailureTests
{
    [Fact]
    public async Task Sync_WhenMyFitnessPalCannotBeReached_DoesNotBlameTheCredentials()
    {
        var result = await SyncAgainst(_ => throw new HttpRequestException("No such host is known"));

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("usually temporary")
            .And.NotContain("password")
            .And.NotBe("Authentication failed");
    }

    /// <summary>A standard OAuth token endpoint answers a wrong password with 400 invalid_grant; 401 is also a refusal.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Sync_WhenMyFitnessPalRefusesTheSignIn_SendsTheTenantToTheirCredentials(HttpStatusCode status)
    {
        var result = await SyncAgainst(_ => Answer(status, "{\"error\":\"invalid_grant\"}"));

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("did not accept this sign-in");
    }

    private static async Task<SyncResult> SyncAgainst(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        using var authClient = new HttpClient(new FakeHttpHandler(answer));
        using var serviceClient = new HttpClient(new FakeHttpHandler(answer));
        var resolver = new ConnectorServerResolver<MyFitnessPalConnectorConfiguration>(null, null, null);

        using var provider = new MyFitnessPalAuthTokenProvider(
            authClient,
            new ConnectorTokenCache(TimeProvider.System),
            resolver,
            ResolvedTenant.Accessor(),
            NullLogger<MyFitnessPalAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);
        var service = new MyFitnessPalConnectorService(
            serviceClient,
            resolver,
            NullLogger<MyFitnessPalConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            provider,
            Mock.Of<IConnectorConfigurationService>(), timeProvider: TimeProvider.System);

        return await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] },
            new MyFitnessPalConnectorConfiguration { Username = "someone@example.com", Password = "hunter2" },
            CancellationToken.None);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

}
