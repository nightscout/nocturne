using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A link through Nocturne Relay's sign-in broker end to end against a <see cref="FakeRelay"/>: the
/// PKCE challenge, the <c>private_key_jwt</c> client assertion in place of a secret, the RFC 9207
/// <c>iss</c> on the callback, and the relay's own signature and exact issuer on the ID token.
/// </summary>
[Trait("Category", "Unit")]
public class OidcAuthServiceRelaySignInTests : IAsyncLifetime
{
    private const string Code = "relay-code";
    private const string PairwiseSub = "pairwise-subject";

    private readonly RelayRig _rig = new();
    private readonly Mock<IOidcProviderService> _providers = new();
    private readonly Mock<ISubjectService> _subjects = new Mock<ISubjectService>().FindsLocalAccounts();
    private readonly TokenEndpoint _tokenEndpoint = new();
    private readonly Guid _subjectId = Guid.NewGuid();
    private OidcProvider _relay = null!;
    private OidcAuthService _service = null!;

    public async Task InitializeAsync()
    {
        var instanceId = await _rig.ConnectAsync();
        _relay = new OidcProvider
        {
            Id = Guid.CreateVersion7(),
            Name = "Nocturne Relay",
            IssuerUrl = _rig.SignIn.Issuer,
            ClientId = Guid.Parse(instanceId).ToString("D"),
            Scopes = ["openid", "email"],
            IsEnabled = true,
            IsNocturneRelay = true,
        };
        _providers.Setup(p => p.GetProviderByIdAsync(_relay.Id)).ReturnsAsync(() => _relay);
        _providers.Setup(p => p.GetDiscoveryDocumentAsync(_relay.Id)).ReturnsAsync(new OidcDiscoveryDocument
        {
            Issuer = _rig.SignIn.Issuer,
            AuthorizationEndpoint = _rig.SignIn.Issuer + "/authorize",
            TokenEndpoint = _rig.SignIn.Issuer + "/token",
            JwksUri = _rig.SignIn.Issuer + "/jwks",
        });
        _subjects.Setup(s => s.GetRelayPasskeyStandingAsync(_subjectId)).ReturnsAsync(RelayPasskeyStanding.None);
        _subjects
            .Setup(s => s.AttachOidcIdentityAsync(
                _subjectId, _relay.Id, PairwiseSub, _relay.IssuerUrl, It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<OidcAccountName?>(), "google"))
            .ReturnsAsync((OidcLinkOutcome.Created, Guid.NewGuid()));

        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient("OidcProvider")).Returns(() => new HttpClient(_tokenEndpoint));

        _service = new OidcAuthService(
            _providers.Object,
            _subjects.Object,
            Mock.Of<ISessionService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IRefreshTokenService>(),
            http.Object,
            Mock.Of<ITenantMemberService>(),
            Mock.Of<IMemberInviteService>(),
            Mock.Of<ITenantCreationInviteService>(),
            Mock.Of<ITenantRepository>(),
            new SignInCompletion(Mock.Of<ITotpService>(), Mock.Of<ITenantMemberService>(),
                Mock.Of<ISessionService>(), _subjects.Object, Mock.Of<IAuthAuditService>()),
            new NoProviderGrants(),
            _rig.SignIn,
            PendingIdentityLinks.OfferingNothing(),
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = "night.example" }),
            NullLogger<OidcAuthService>.Instance);
    }

    public async Task DisposeAsync() => await _rig.DisposeAsync();

    [Fact]
    public async Task ALinkSendsAnS256ChallengeAndRedeemsTheCodeWithTheVerifierAndAClientAssertion()
    {
        var (challenge, state, nonce) = await StartLinkAsync();
        _tokenEndpoint.IdToken = IdToken(nonce);

        var result = await _service.HandleLinkCallbackAsync(
            Code, state, state, _subjectId, callbackIssuer: _rig.SignIn.Issuer);

        result.Success.Should().BeTrue(result.ErrorDescription);
        var form = _tokenEndpoint.Form!;
        form["grant_type"].Should().Be("authorization_code");
        form["code"].Should().Be(Code);
        form["client_id"].Should().Be(_relay.ClientId);
        form["redirect_uri"].Should().Be("https://night.example/api/auth/oidc/link/callback");
        OidcAuthService.CodeChallengeOf(form["code_verifier"]!).Should().Be(challenge);
        form["client_assertion_type"].Should().Be("urn:ietf:params:oauth:client-assertion-type:jwt-bearer");
        var assertion = JsonNode.Parse(Base64Url.DecodeFromChars(form["client_assertion"]!.Split('.')[1]))!;
        assertion["iss"]!.GetValue<string>().Should().Be(_relay.ClientId);
        assertion["aud"]!.GetValue<string>().Should().Be(_rig.SignIn.Issuer);
        _tokenEndpoint.Authorization.Should().BeNull("the relay authenticates the client by its assertion, never a secret");
    }

    [Fact]
    public async Task AnotherProviderGetsNoChallenge()
    {
        var google = new OidcProvider
        {
            Id = Guid.CreateVersion7(), Name = "Google", IssuerUrl = "https://accounts.google.com",
            ClientId = "nocturne", Scopes = ["openid"], IsEnabled = true,
        };
        _providers.Setup(p => p.GetProviderByIdAsync(google.Id)).ReturnsAsync(google);
        _providers.Setup(p => p.GetDiscoveryDocumentAsync(google.Id)).ReturnsAsync(new OidcDiscoveryDocument
        {
            Issuer = google.IssuerUrl, AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth",
        });

        var request = await _service.GenerateAuthorizationUrlAsync(google.Id);

        HttpUtility.ParseQueryString(new Uri(request.AuthorizationUrl).Query)["code_challenge"].Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://accounts.google.com")]
    [InlineData("https://relay.test/api/v1/signin/")]
    public async Task ACallbackThatDoesNotNameTheBrokerAsIssuerIsRefusedBeforeTheCodeIsRedeemed(string? iss)
    {
        var (_, state, nonce) = await StartLinkAsync();
        _tokenEndpoint.IdToken = IdToken(nonce);

        var result = await _service.HandleLinkCallbackAsync(Code, state, state, _subjectId, callbackIssuer: iss);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("invalid_issuer");
        _tokenEndpoint.Form.Should().BeNull();
    }

    [Fact]
    public async Task AnIdTokenTheRelayDidNotSignIsRefused()
    {
        var (_, state, nonce) = await StartLinkAsync();
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _tokenEndpoint.IdToken = _rig.Relay.MintIdToken(Claims(nonce), signWith: stranger);

        var result = await _service.HandleLinkCallbackAsync(
            Code, state, state, _subjectId, callbackIssuer: _rig.SignIn.Issuer);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("invalid_id_token");
        VerifyNothingAttached();
    }

    [Fact]
    public async Task AnIdTokenWhoseIssuerOnlyLooselyMatchesTheBrokerIsRefused()
    {
        var (_, state, nonce) = await StartLinkAsync();
        var claims = Claims(nonce);
        claims["iss"] = _rig.SignIn.Issuer + "/";
        _tokenEndpoint.IdToken = _rig.Relay.MintIdToken(claims);

        var result = await _service.HandleLinkCallbackAsync(
            Code, state, state, _subjectId, callbackIssuer: _rig.SignIn.Issuer);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("invalid_id_token");
        VerifyNothingAttached();
    }

    [Fact]
    public async Task AnIdTokenForAnotherInstanceIsRefused()
    {
        var (_, state, nonce) = await StartLinkAsync();
        var claims = Claims(nonce);
        claims["aud"] = Guid.NewGuid().ToString("D");
        _tokenEndpoint.IdToken = _rig.Relay.MintIdToken(claims);

        var result = await _service.HandleLinkCallbackAsync(
            Code, state, state, _subjectId, callbackIssuer: _rig.SignIn.Issuer);

        result.Success.Should().BeFalse();
        VerifyNothingAttached();
    }

    [Fact]
    public async Task AnIdTokenCarryingAnotherSignInsNonceIsRefused()
    {
        var (_, state, _) = await StartLinkAsync();
        _tokenEndpoint.IdToken = IdToken("another-sign-in");

        var result = await _service.HandleLinkCallbackAsync(
            Code, state, state, _subjectId, callbackIssuer: _rig.SignIn.Issuer);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("invalid_nonce");
        VerifyNothingAttached();
    }

    [Fact]
    public async Task ARefusedCodeIsReportedAsTheRelayBeingUnavailable()
    {
        var (_, state, _) = await StartLinkAsync();
        _tokenEndpoint.Refuse = true;

        var result = await _service.HandleLinkCallbackAsync(
            Code, state, state, _subjectId, callbackIssuer: _rig.SignIn.Issuer);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("relay_unavailable");
        VerifyNothingAttached();
    }

    [Fact]
    public async Task WithoutTheKeyTheRelayHoldsTheCodeIsNotRedeemedAndTheRelayIsNamedAsUnavailable()
    {
        var (_, state, _) = await StartLinkAsync();
        await _rig.Store.DeleteAsync(CancellationToken.None);

        var result = await _service.HandleLinkCallbackAsync(
            Code, state, state, _subjectId, callbackIssuer: _rig.SignIn.Issuer);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("relay_unavailable");
        _tokenEndpoint.Form.Should().BeNull();
    }

    [Fact]
    public async Task AnOwnerWithoutAPasskeyCannotStartALink()
    {
        _subjects.Setup(s => s.GetRelayPasskeyStandingAsync(_subjectId))
            .ReturnsAsync(new RelayPasskeyStanding(IsOwner: true, Passkeys: 0, RelayIdentities: 0, OtherIdentities: 1));

        var act = () => _service.GenerateLinkAuthorizationUrlAsync(_relay.Id, _subjectId);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task AnOwnerWhoRemovedTheirPasskeysDuringTheLinkIsRefusedAtTheCallback()
    {
        var (_, state, nonce) = await StartLinkAsync();
        _tokenEndpoint.IdToken = IdToken(nonce);
        _subjects.Setup(s => s.GetRelayPasskeyStandingAsync(_subjectId))
            .ReturnsAsync(new RelayPasskeyStanding(IsOwner: true, Passkeys: 0, RelayIdentities: 0, OtherIdentities: 1));

        var result = await _service.HandleLinkCallbackAsync(
            Code, state, state, _subjectId, callbackIssuer: _rig.SignIn.Issuer);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("relay_passkey_required");
        VerifyNothingAttached();
    }

    [Fact]
    public async Task TheRelayCannotSetUpTheFirstOwner()
    {
        var act = () => _service.GenerateSetupAuthorizationUrlAsync(_relay.Id, _subjectId);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void OnlyTheBrokersIssuerIsTheRelay()
    {
        _service.IsRelayIssuer(_rig.SignIn.Issuer).Should().BeTrue();
        _service.IsRelayIssuer("https://accounts.google.com").Should().BeFalse();
        _service.IsRelayIssuer(null).Should().BeFalse();
    }

    private async Task<(string Challenge, string State, string Nonce)> StartLinkAsync()
    {
        var request = await _service.GenerateLinkAuthorizationUrlAsync(_relay.Id, _subjectId);
        var query = HttpUtility.ParseQueryString(new Uri(request.AuthorizationUrl).Query);
        query["code_challenge_method"].Should().Be("S256");
        query["client_id"].Should().Be(_relay.ClientId);
        return (
            query["code_challenge"] ?? throw new InvalidOperationException("the authorization URL has no code_challenge"),
            request.State,
            request.Nonce ?? throw new InvalidOperationException("the link request has no nonce"));
    }

    private JsonObject Claims(string nonce) => new()
    {
        ["iss"] = _rig.SignIn.Issuer,
        ["sub"] = PairwiseSub,
        ["aud"] = _relay.ClientId,
        ["nonce"] = nonce,
        ["idp"] = "google",
        ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        ["exp"] = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
    };

    private string IdToken(string nonce) => _rig.Relay.MintIdToken(Claims(nonce));

    private void VerifyNothingAttached() =>
        _subjects.Verify(
            s => s.AttachOidcIdentityAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<OidcAccountName?>(), It.IsAny<string?>(), It.IsAny<OidcLinkAudit?>()),
            Times.Never);

    /// <summary>The broker's token endpoint: records the form and the Authorization header it was sent, and answers the ID token.</summary>
    private sealed class TokenEndpoint : HttpMessageHandler
    {
        public string IdToken { get; set; } = "";

        public bool Refuse { get; set; }

        public System.Collections.Specialized.NameValueCollection? Form { get; private set; }

        public string? Authorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            Authorization = request.Headers.Authorization?.ToString();
            if (Refuse)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    new JsonObject { ["access_token"] = "a", ["id_token"] = IdToken, ["token_type"] = "Bearer" }.ToJsonString(),
                    Encoding.UTF8, "application/json"),
            };
        }
    }
}
