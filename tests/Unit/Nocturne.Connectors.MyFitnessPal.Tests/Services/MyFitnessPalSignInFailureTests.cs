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
using Nocturne.Core.Models.Connectors;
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
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    /// <summary>
    ///     Unverified for a wrong password: MyFitnessPal documents 400 with an OAuth error for its token
    ///     endpoint, but not for the password grant.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Sync_WhenMyFitnessPalRefusesTheSignIn_SignsInOnceAndSendsTheTenantToTheirCredentials_Unverified(
        HttpStatusCode status)
    {
        var requests = 0;
        var result = await SyncAgainst(_ =>
        {
            requests++;
            return Answer(status, "{\"error\":\"invalid_grant\"}");
        });

        requests.Should().Be(1);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    /// <summary>
    ///     A refused refresh token with no password to fall back on is cleared only by connecting
    ///     again, so it is not reported as a wrong password.
    /// </summary>
    [Fact]
    public async Task Sync_WhenTheRefreshTokenIsRefusedAndNoPasswordIsSet_AsksTheTenantToConnectAgain()
    {
        var result = await SyncAgainst(
            _ => Answer(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}"),
            new MyFitnessPalConnectorConfiguration { Username = "someone@example.com", RefreshToken = "revoked" });

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInReconnectRequired);
    }

    [Fact]
    public async Task Sync_WhenTheRefreshFailsForAnOutageAndNoPasswordIsSet_DoesNotBlameTheCredentials()
    {
        var result = await SyncAgainst(
            _ => Answer(HttpStatusCode.ServiceUnavailable, "{}"),
            new MyFitnessPalConnectorConfiguration { Username = "someone@example.com", RefreshToken = "kept" });

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    private static async Task<SyncResult> SyncAgainst(
        Func<HttpRequestMessage, HttpResponseMessage> answer, MyFitnessPalConnectorConfiguration? config = null)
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
            config ?? new MyFitnessPalConnectorConfiguration { Username = "someone@example.com", Password = "hunter2" },
            CancellationToken.None);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

}
