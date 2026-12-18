using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Eversense.Configurations;
using Nocturne.Connectors.Eversense.Services;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.Eversense.Tests.Services;

/// <summary>
///     What a Eversense sync that could not sign in tells the tenant. The token provider is the only
///     place that saw why, so its classification has to reach the result: a source that never
///     answered has no credential to fix.
/// </summary>
public class EversenseSignInFailureTests
{
    [Fact]
    public async Task Sync_WhenEversenseCannotBeReached_DoesNotBlameTheCredentials()
    {
        var result = await SyncAgainst(_ => throw new HttpRequestException("No such host is known"));

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("usually temporary")
            .And.NotContain("password")
            .And.NotBe("Authentication failed");
    }

    /// <summary>
    ///     Eversense's token endpoint answers a wrong password with 400 invalid_grant and code 6008, as
    ///     the Eversense 365 app reads it (<c>IamTokenError</c>), never 401.
    /// </summary>
    [Fact]
    public async Task Sync_WhenEversenseRefusesTheSignIn_SendsTheTenantToTheirCredentials()
    {
        var requests = 0;
        var result = await SyncAgainst(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    "{\"error\":\"invalid_grant\",\"error_description\":\"invalid credentials.RemainingAttempt:2\",\"error_code\":6008}")
            };
        });

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("did not accept this sign-in");
        requests.Should().Be(1);
    }

    /// <summary>
    ///     A locked account (code 5005) is not retried even when the status looks transient: every
    ///     attempt would extend the 30-minute lockout.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Sync_WhenEversenseHasLockedTheAccount_SignsInOnceAndBlamesTheCredentials(HttpStatusCode status)
    {
        var requests = 0;
        var result = await SyncAgainst(_ =>
        {
            requests++;
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(
                    "{\"error\":\"invalid_grant\",\"error_description\":\"locked out\",\"error_code\":5005}")
            };
        });

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("did not accept this sign-in");
        requests.Should().Be(1);
    }

    private static async Task<SyncResult> SyncAgainst(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        using var authClient = new HttpClient(new FakeHttpHandler(answer));
        using var serviceClient = new HttpClient(new FakeHttpHandler(answer));
        var resolver = new ConnectorServerResolver<EversenseConnectorConfiguration>(null, null, null);

        using var provider = new EversenseAuthTokenProvider(
            authClient,
            new ConnectorTokenCache(TimeProvider.System),
            resolver,
            ResolvedTenant.Accessor(),
            NullLogger<EversenseAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);
        var service = new EversenseConnectorService(
            serviceClient,
            resolver,
            NullLogger<EversenseConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            provider, timeProvider: TimeProvider.System);

        return await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            new EversenseConnectorConfiguration { Username = "someone@example.com", Password = "hunter2", Server = "US" },
            CancellationToken.None);
    }

}
