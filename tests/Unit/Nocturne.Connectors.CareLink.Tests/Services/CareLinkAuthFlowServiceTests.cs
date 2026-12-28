using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Services;

public class CareLinkAuthFlowServiceTests
{
    [Theory]
    [InlineData("EU", CareLinkConstants.Discovery.EuBaseUrl)]
    [InlineData("US", CareLinkConstants.Discovery.UsBaseUrl)]
    [InlineData("eu", CareLinkConstants.Discovery.EuBaseUrl)]
    public void GetDiscoveryUrl_ReturnsCorrectUrl(string server, string expectedBase)
    {
        var url = CareLinkAuthFlowService.GetDiscoveryUrl(server);
        url.Should().Be($"{expectedBase}{CareLinkConstants.Discovery.DiscoveryPath}");
    }

    [Fact]
    public void GeneratePkce_ProducesValidCodeVerifierAndChallenge()
    {
        var (verifier, challenge) = CareLinkAuthFlowService.GeneratePkce();
        verifier.Should().NotBeNullOrEmpty();
        challenge.Should().NotBeNullOrEmpty();
        verifier.Should().NotBe(challenge);
        verifier.Should().NotContainAny("+", "/", "=");
        challenge.Should().NotContainAny("+", "/", "=");
    }

    /// <summary>
    /// CareLink's Auth0 tenant sits behind CloudFront, whose WAF answers any request carrying no
    /// User-Agent with a 403 "Request blocked" HTML page instead of reaching Auth0 at all. Since
    /// HttpClient sends no User-Agent by default, every request this service makes must carry one.
    /// </summary>
    [Fact]
    public async Task ExchangeCodeAsync_SendsAUserAgent()
    {
        var handler = new CareLinkFakeHandler();
        using var flow = new CareLinkAuthFlowService(NullLogger.Instance, handler);

        var result = await flow.ExchangeCodeAsync(
            "auth-code", "code-verifier", CareLinkFakeHandler.ClientId, CareLinkFakeHandler.TokenUrl,
            "com.medtronic.carepartner:/sso", CareLinkFakeHandler.Audience, CancellationToken.None);

        result.Should().NotBeNull();
        result!.AccessToken.Should().Be("new-access-token");
        handler.Requests.Should().NotBeEmpty();
        handler.Requests.Should().OnlyContain(r => r.UserAgent != null,
            "CloudFront blocks requests with no User-Agent before they reach Auth0");
    }

    [Fact]
    public async Task ResolveSsoParametersAsync_ReturnsClientIdAndTokenUrlFromDiscovery()
    {
        var handler = new CareLinkFakeHandler();
        using var flow = new CareLinkAuthFlowService(NullLogger.Instance, handler);

        var sso = await flow.ResolveSsoParametersAsync("EU", CancellationToken.None);

        sso.Should().NotBeNull();
        sso!.ClientId.Should().Be(CareLinkFakeHandler.ClientId);
        sso.TokenUrl.Should().Be(CareLinkFakeHandler.TokenUrl);
        sso.Audience.Should().Be(CareLinkFakeHandler.Audience);
        handler.Requests.Should().OnlyContain(r => r.UserAgent != null);
    }

    /// <summary>
    /// The fake leaves the authorize endpoint unmodelled, so it answers 404 and never serves a login
    /// form. That is the WAF-block or changed-markup case, which a repeat cannot clear.
    /// </summary>
    [Fact]
    public async Task LoginAsync_WhenTheAuthorizeEndpointNeverYieldsAForm_ReturnsNonRetryableVerdict()
    {
        var handler = new CareLinkFakeHandler();
        using var flow = new CareLinkAuthFlowService(NullLogger.Instance, handler);

        var (result, shouldRetry) = await flow.LoginAsync(
            "user@example.com", "hunter2", "EU", CancellationToken.None);

        result.Should().BeNull();
        shouldRetry.Should().BeFalse();
    }

    [Fact]
    public async Task LoginAsync_WhenTheLoginFormHasNoAction_ReturnsNonRetryableVerdict()
    {
        var handler = new CareLinkFakeHandler
        {
            AuthorizeBody = "<html><form method=\"post\"><input type=\"hidden\" name=\"state\" value=\"s\" /></form></html>",
        };
        using var flow = new CareLinkAuthFlowService(NullLogger.Instance, handler);

        var (result, shouldRetry) = await flow.LoginAsync(
            "user@example.com", "hunter2", "EU", CancellationToken.None);

        result.Should().BeNull();
        shouldRetry.Should().BeFalse();
    }

    [Fact]
    public async Task LoginAsync_AuthorizeReturns403WithNoForm_SendsOnlyOneAuthorizeRequest()
    {
        var handler = new CareLinkFakeHandler
        {
            AuthorizeResponses =
            [
                new CareLinkFakeHandler.AuthorizeResponse(
                    HttpStatusCode.Forbidden, null, "<html><body>Request blocked</body></html>"),
            ],
        };
        using var flow = new CareLinkAuthFlowService(NullLogger.Instance, handler);

        var (result, shouldRetry) = await flow.LoginAsync("user", "pass", "EU", CancellationToken.None);

        result.Should().BeNull();
        shouldRetry.Should().BeFalse();
        handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Url.Contains("/authorize")).Should().Be(1);
    }

    [Fact]
    public async Task LoginAsync_RedirectChainEndsInForm_ExchangesCode()
    {
        var handler = new CareLinkFakeHandler
        {
            CredentialPostUrl = "https://carelink-login.minimed.eu/login",
            AuthorizeResponses =
            [
                new CareLinkFakeHandler.AuthorizeResponse(
                    HttpStatusCode.Found, "https://carelink-login.minimed.eu/authorize?step=2", null),
                new CareLinkFakeHandler.AuthorizeResponse(
                    HttpStatusCode.Found, "https://carelink-login.minimed.eu/authorize?step=3", null),
                new CareLinkFakeHandler.AuthorizeResponse(HttpStatusCode.OK, null,
                    "<form action=\"https://carelink-login.minimed.eu/login\">" +
                    "<input type=\"hidden\" name=\"state\" value=\"abc\"></form>"),
            ],
        };
        using var flow = new CareLinkAuthFlowService(NullLogger.Instance, handler);

        var (result, shouldRetry) = await flow.LoginAsync("user", "pass", "EU", CancellationToken.None);

        result.Should().NotBeNull();
        result!.AccessToken.Should().Be("new-access-token");
        shouldRetry.Should().BeFalse();
        handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Url.Contains("/authorize")).Should().Be(3);
    }

    [Theory]
    [InlineData(HttpStatusCode.MultipleChoices, 2)]
    [InlineData(HttpStatusCode.BadRequest, 1)]
    public async Task LoginAsync_FollowsALocationOnlyOnA3xx(HttpStatusCode status, int authorizeRequests)
    {
        var handler = new CareLinkFakeHandler
        {
            CredentialPostUrl = "https://carelink-login.minimed.eu/login",
            AuthorizeResponses =
            [
                new CareLinkFakeHandler.AuthorizeResponse(
                    status, "https://carelink-login.minimed.eu/authorize?step=2", null),
                new CareLinkFakeHandler.AuthorizeResponse(HttpStatusCode.OK, null,
                    "<form action=\"https://carelink-login.minimed.eu/login\">" +
                    "<input type=\"hidden\" name=\"state\" value=\"abc\"></form>"),
            ],
        };
        using var flow = new CareLinkAuthFlowService(NullLogger.Instance, handler);

        await flow.LoginAsync("user", "pass", "EU", CancellationToken.None);

        handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Url.Contains("/authorize"))
            .Should().Be(authorizeRequests);
    }

    [Theory]
    [InlineData("http:a.example/x")]
    [InlineData("http:/a.example/x")]
    public async Task LoginAsync_RedirectWhoseAddressDoesNotParse_EndsTheSignInWithoutNamingIt(string location)
    {
        var handler = new CareLinkFakeHandler
        {
            AuthorizeResponses = [new CareLinkFakeHandler.AuthorizeResponse(HttpStatusCode.Found, location, null)],
        };
        var logger = new ListLogger();
        using var flow = new CareLinkAuthFlowService(logger, handler);

        var (result, shouldRetry) = await flow.LoginAsync("user", "pass", "EU", CancellationToken.None);

        result.Should().BeNull();
        shouldRetry.Should().BeFalse();
        handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Url.Contains("/authorize")).Should().Be(1);
        logger.Warnings.Should().ContainSingle(w => w.Contains("302") && w.Contains("did not parse"));
        logger.Text.Should().NotContain(text => text.Contains("a.example"));
    }

    [Fact]
    public async Task LoginAsync_LogsNothingOfTheAuthorizeAddressThatBelongsToTheSignIn()
    {
        var handler = new CareLinkFakeHandler
        {
            CredentialPostUrl = "https://carelink-login.example/login",
            AuthorizeBody = "<form action=\"https://carelink-login.example/login\"></form>",
        };
        var logger = new ListLogger();
        using var flow = new CareLinkAuthFlowService(logger, handler);

        var (result, _) = await flow.LoginAsync("user", "pass", "EU", CancellationToken.None);

        result.Should().NotBeNull();
        var authorize = handler.Requests.Single(r => r.Url.Contains("/authorize"));
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(authorize.Url).Query);
        foreach (var parameter in new[] { "state", "code_challenge" })
        {
            query[parameter].Should().NotBeNullOrEmpty();
            logger.Text.Should().NotContain(text => text.Contains(query[parameter]!));
        }

        logger.Messages.Should().Contain($"Requesting the authorize page of https://{CareLinkFakeHandler.LoginHost}");
    }

    [Fact]
    public async Task FetchUserInfoAsync_ReadsTheUsernameAndCountryOfTheAccount()
    {
        var handler = new FakeHttpHandler().On(CareLinkConstants.Endpoints.UsersMe,
            _ => FakeHttpHandler.Json("""{ "username": "carer@example.com", "country": "AU" }"""));
        using var flow = new CareLinkAuthFlowService(NullLogger.Instance, handler);

        var user = await flow.FetchUserInfoAsync("access-token", "EU", CancellationToken.None);

        user!.Username.Should().Be("carer@example.com");
        user.Country.Should().Be("AU");
        handler.Requests.Should().ContainSingle().Which.Authorization.Should().Be("Bearer access-token");
    }

    [Fact]
    public async Task LoginAsync_RedirectLoop_StopsAfterMaxRedirects()
    {
        var handler = new CareLinkFakeHandler
        {
            AuthorizeResponses =
            [
                new CareLinkFakeHandler.AuthorizeResponse(
                    HttpStatusCode.Found, "https://carelink-login.minimed.eu/authorize?loop=1", null),
            ],
        };
        using var flow = new CareLinkAuthFlowService(NullLogger.Instance, handler);

        var (result, shouldRetry) = await flow.LoginAsync("user", "pass", "EU", CancellationToken.None);

        result.Should().BeNull();
        shouldRetry.Should().BeFalse();
        handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Url.Contains("/authorize")).Should().Be(10);
    }
}
