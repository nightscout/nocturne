using System.Collections.Specialized;
using System.Net;
using System.Text;
using System.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// Which providers get a PKCE challenge, and that the verifier of a challenge sent, and only that
/// one, is redeemed with the code. Nocturne Relay always gets one
/// (<see cref="OidcAuthServiceRelaySignInTests"/>).
/// </summary>
[Trait("Category", "Unit")]
public class OidcAuthServicePkceTests
{
    private readonly Mock<IOidcProviderService> _providers = new();
    private readonly TokenEndpoint _tokenEndpoint = new();
    private readonly OidcProvider _provider = new()
    {
        Id = Guid.CreateVersion7(),
        Name = "Keycloak",
        IssuerUrl = "https://issuer.example",
        ClientId = "nocturne",
        ClientSecret = "client-secret",
        Scopes = ["openid"],
        IsEnabled = true,
    };

    private OidcAuthService Service(params string[] challengeMethods)
    {
        _providers.Setup(p => p.GetProviderByIdAsync(_provider.Id)).ReturnsAsync(_provider);
        _providers.Setup(p => p.GetDiscoveryDocumentAsync(_provider.Id, It.IsAny<bool>())).ReturnsAsync(new OidcDiscoveryDocument
        {
            Issuer = _provider.IssuerUrl,
            AuthorizationEndpoint = "https://issuer.example/authorize",
            TokenEndpoint = "https://issuer.example/token",
            CodeChallengeMethodsSupported = [.. challengeMethods],
        });

        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient("OidcProvider")).Returns(() => new HttpClient(_tokenEndpoint));

        return new OidcAuthService(
            _providers.Object,
            Mock.Of<ISubjectService>(),
            Mock.Of<ISessionService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IRefreshTokenService>(),
            http.Object,
            Mock.Of<ITenantMemberService>(),
            Mock.Of<IMemberInviteService>(),
            Mock.Of<ITenantCreationInviteService>(),
            Mock.Of<ITenantRepository>(),
            new SignInCompletion(Mock.Of<ITotpService>(), Mock.Of<ITenantMemberService>(),
                Mock.Of<ISessionService>(), Mock.Of<ISubjectService>(), Mock.Of<IAuthAuditService>()),
            new NoProviderGrants(),
            Mock.Of<IRelaySignIn>(),
            PendingIdentityLinks.OfferingNothing(),
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example" }),
            NullLogger<OidcAuthService>.Instance);
    }

    [Fact]
    public async Task AProviderThatListsS256GetsAChallengeAndItsVerifierBesideTheClientSecret()
    {
        var service = Service("plain", "S256");

        var first = await service.GenerateAuthorizationUrlAsync(_provider.Id);
        var second = await service.GenerateAuthorizationUrlAsync(_provider.Id);
        await service.HandleCallbackAsync("code", first.State, first.State);

        var query = Query(first);
        query["code_challenge_method"].Should().Be("S256");
        PkceValidator.ValidateCodeChallenge(_tokenEndpoint.Form!["code_verifier"]!, query["code_challenge"]!).Should().BeTrue();
        _tokenEndpoint.Authorization.Should().StartWith("Basic ", "PKCE comes beside the client secret, not in its place");
        Query(second)["code_challenge"].Should().NotBe(query["code_challenge"], "each sign-in has a verifier of its own");
    }

    [Theory]
    [InlineData]
    [InlineData("plain")]
    [InlineData("s256")]
    public async Task AProviderThatDoesNotListS256GetsNeitherAChallengeNorAVerifier(params string[] challengeMethods)
    {
        var service = Service(challengeMethods);

        var request = await service.GenerateAuthorizationUrlAsync(_provider.Id);
        await service.HandleCallbackAsync("code", request.State, request.State);

        Query(request).AllKeys.Should().NotContain(["code_challenge", "code_challenge_method"]);
        _tokenEndpoint.Form!["code"].Should().Be("code");
        _tokenEndpoint.Form.AllKeys.Should().NotContain("code_verifier");
    }

    private static NameValueCollection Query(OidcAuthorizationRequest request) =>
        HttpUtility.ParseQueryString(new Uri(request.AuthorizationUrl).Query);

    /// <summary>Records the exchange and refuses it: these tests end at what was sent.</summary>
    private sealed class TokenEndpoint : HttpMessageHandler
    {
        public NameValueCollection? Form { get; private set; }

        public string? Authorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            Authorization = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}
