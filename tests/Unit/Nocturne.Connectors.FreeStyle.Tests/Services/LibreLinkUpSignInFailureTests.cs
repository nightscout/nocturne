using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.FreeStyle.Services;
using Nocturne.Core.Models.Connectors;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.FreeStyle.Tests.Services;

/// <summary>
///     What a LibreLinkUp sync that could not sign in tells the tenant. The token provider is the only
///     place that saw why, so its classification has to reach the result: a source that never
///     answered has no credential to fix.
/// </summary>
public class LibreLinkUpSignInFailureTests
{
    [Fact]
    public async Task Sync_WhenLibreLinkUpCannotBeReached_DoesNotBlameTheCredentials()
    {
        var result = await SyncAgainst(_ => throw new HttpRequestException("No such host is known"));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    [Fact]
    public async Task Sync_WhenLibreLinkUpAnswersAServerError_DoesNotBlameTheCredentials()
    {
        var result = await SyncAgainst(_ => Answer(HttpStatusCode.NotImplemented, "{}"));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    [Fact]
    public async Task Sync_WhenLibreLinkUpRefusesTheSignIn_SendsTheTenantToTheirCredentials()
    {
        // LibreLinkUp answers a wrong password with 200 and the refusal in the body.
        var result = await SyncAgainst(_ => Answer(HttpStatusCode.OK, """{"status":2,"error":{"message":"notAuthenticated"}}"""));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    [Fact]
    public async Task Sync_WhenLibreLinkUpWantsTheAccountToAcceptNewTerms_SendsTheTenantToTheirAccount()
    {
        // No retry clears this 200: only the account holder accepting the terms in the app does.
        var result = await SyncAgainst(_ => Answer(
            HttpStatusCode.OK, """{"status":4,"data":{"step":{"type":"tou","componentName":"AcceptDocument"}}}"""));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInAccountActionRequired);
    }

    [Fact]
    public async Task Sync_WhenLibreLinkUpLockedTheAccount_SaysSoAfterOneSignIn()
    {
        var signIns = 0;

        var result = await SyncAgainst(_ =>
        {
            signIns++;
            return Answer(HttpStatusCode.OK, """{"status":429,"data":{"code":60,"message":"locked"}}""");
        });

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInAccountLocked);
        signIns.Should().Be(1);
    }

    [Fact]
    public async Task Sync_WhenTheAccountIsInAnotherRegion_SaysSoAfterOneSignIn()
    {
        var signIns = 0;

        var result = await SyncAgainst(_ =>
        {
            signIns++;
            return Answer(HttpStatusCode.OK, """{"status":0,"data":{"redirect":true,"region":"us"}}""");
        });

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInWrongServer);
        signIns.Should().Be(1);
    }

    [Theory]
    [InlineData("""{"status":0,"data":{"redirect":false,"region":"us"}}""")]
    [InlineData("""{"status":0,"data":{}}""")]
    [InlineData("""{"status":0}""")]
    public async Task Sync_WhenTheAnswerHoldsNoTokenAndNoRedirect_DoesNotBlameTheRegion(string body)
    {
        var result = await SyncAgainst(_ => Answer(HttpStatusCode.OK, body));

        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    [Fact]
    public async Task Sync_WhenLibreLinkUpRefusesTheSignIn_SendsTheTenantToTheirCredentialsWithAStatus()
    {
        var result = await SyncAgainst(_ => Answer(HttpStatusCode.Unauthorized, "{}"));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    private static async Task<SyncResult> SyncAgainst(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        using var authClient = new HttpClient(new FakeHttpHandler(answer));
        using var serviceClient = new HttpClient(new FakeHttpHandler(answer));
        var resolver = new ConnectorServerResolver<LibreLinkUpConnectorConfiguration>(
            null, null, LibreLinkUpConstants.ServerOf("EU"));

        using var provider = new LibreLinkAuthTokenProvider(
            authClient,
            new ConnectorTokenCache(TimeProvider.System),
            resolver,
            ResolvedTenant.Accessor(),
            NullLogger<LibreLinkAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);
        var service = new LibreConnectorService(
            serviceClient,
            resolver,
            NullLogger<LibreConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            provider, timeProvider: TimeProvider.System);

        return await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            new LibreLinkUpConnectorConfiguration { Username = "someone@example.com", Password = "hunter2" },
            CancellationToken.None);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

}
