using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models.Connectors;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
///     What a Glooko sync that could not sign in tells the tenant. The token provider is the only
///     place that saw why, so its classification has to reach the result: a source that never
///     answered has no credential to fix.
/// </summary>
public class GlookoSignInFailureTests
{
    [Fact]
    public async Task Sync_WhenGlookoCannotBeReached_DoesNotBlameTheCredentials()
    {
        var result = await SyncAgainst(_ => throw new HttpRequestException("No such host is known"));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    [Fact]
    public async Task Sync_WhenGlookoAnswersAServerError_DoesNotBlameTheCredentials()
    {
        var result = await SyncAgainst(_ => Answer(HttpStatusCode.ServiceUnavailable, "{}"));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    [Fact]
    public async Task Sync_WhenGlookoRefusesTheSignIn_SendsTheTenantToTheirCredentials()
    {
        var result = await SyncAgainst(_ => Answer(HttpStatusCode.Unauthorized, "{}"));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    [Theory]
    [InlineData("two_fa_required", true, true)]
    [InlineData("two_fa_required", false, true)]
    [InlineData("two_fa_required", true, false)]
    [InlineData("twoFaRequired", true, false)]
    [InlineData("twoFactorRequired", true, true)]
    public async Task Sync_WhenGlookoAsksForATwoFactorCode_SaysSoAndSendsNothingMore(
        string property, bool withCookie, bool useV3Api)
    {
        var requests = new List<string>();

        var result = await SyncAgainst(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return SignInAnswer($"{{\"success\":true,\"{property}\":true}}", withCookie);
        }, useV3Api);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.GlookoTwoFactorRequired);
        requests.Should().Equal(useV3Api ? GlookoConstants.V3SignInPath : GlookoConstants.SignInPath);
    }

    [Theory]
    [InlineData("{\"success\":false,\"two_fa_required\":false}")]
    [InlineData("{\"success\":false,\"two_fa_required\":null}")]
    [InlineData("{\"success\":false}")]
    [InlineData("[]")]
    [InlineData("<html></html>")]
    public async Task Sync_WhenGlookoGivesNoSessionAndAsksForNoCode_DoesNotNameTwoFactor(string body)
    {
        var result = await SyncAgainst(_ => SignInAnswer(body, withCookie: false));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    private static HttpResponseMessage SignInAnswer(string body, bool withCookie)
    {
        var response = Answer(HttpStatusCode.OK, body);
        if (withCookie)
            response.Headers.TryAddWithoutValidation(
                "Set-Cookie", $"{GlookoConstants.SessionCookieName}=session-abc; Path=/; HttpOnly");
        return response;
    }

    private static async Task<SyncResult> SyncAgainst(
        Func<HttpRequestMessage, HttpResponseMessage> answer, bool useV3Api = true)
    {
        using var authClient = new HttpClient(new FakeHttpHandler(answer));
        using var serviceClient = new HttpClient(new FakeHttpHandler(answer));
        var resolver = new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null);

        using var provider = new GlookoAuthTokenProvider(
            authClient,
            new ConnectorTokenCache(TimeProvider.System),
            resolver,
            ResolvedTenant.Accessor(),
            NullLogger<GlookoAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);
        var service = new GlookoConnectorService(
            serviceClient,
            resolver,
            NullLogger<GlookoConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            provider, timeProvider: TimeProvider.System);

        return await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            new GlookoConnectorConfiguration
            {
                Email = "someone@example.com",
                Password = "hunter2",
                Server = GlookoConstants.RegionUS,
                UseV3Api = useV3Api,
            },
            CancellationToken.None);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

}
