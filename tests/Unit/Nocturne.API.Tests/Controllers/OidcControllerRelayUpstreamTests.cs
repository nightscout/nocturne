using System.Text.Json;
using System.Web;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Auth;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// Nocturne Relay offered as one sign-in per upstream provider it lists: the choices the sign-in page
/// and the account page show, the <c>idp</c> a choice sends the relay, and the refusals when the
/// upstream is not offered or the plan no longer includes relay sign-in.
/// </summary>
/// <remarks>
/// The provider service and its rows are real (SQLite); the relay's offer, which follows this
/// instance's plan (<see cref="RelaySignIn.OfferAsync"/>), is set per test. The relay row's cached
/// discovery document stands in for the relay's, so nothing here reaches the network.
/// </remarks>
[Trait("Category", "Unit")]
public sealed class OidcControllerRelayUpstreamTests : IDisposable
{
    private const string RelayIssuer = "https://relay.example/api/v1/signin";
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly Guid _relay = Guid.CreateVersion7();
    private readonly string _clientId = Guid.NewGuid().ToString("D");
    private readonly Mock<IRelaySignIn> _relaySignIn = new();
    private readonly Mock<ISubjectService> _subjects = new();
    private readonly OidcController _controller;

    public OidcControllerRelayUpstreamTests()
    {
        var contexts = _db.ContextFactory.AsNocturneFactory();
        var providers = new OidcProviderService(
            new OidcProviderRepository(contexts),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<OidcProviderService>.Instance,
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions()),
            new ConfiguredOidcProviderIds(),
            _relaySignIn.Object);
        _relaySignIn.SetupGet(r => r.Issuer).Returns(RelayIssuer);
        var subjectRows = new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System);
        _subjects.Setup(s => s.ListWorkingRelayUpstreamsAsync())
            .Returns(() => subjectRows.ListWorkingRelayUpstreamsAsync(CancellationToken.None));
        _subjects.Setup(s => s.GetRelayPasskeyStandingAsync(It.IsAny<Guid>())).ReturnsAsync(RelayPasskeyStanding.None);

        var auth = new OidcAuthService(
            providers,
            _subjects.Object,
            Mock.Of<ISessionService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IRefreshTokenService>(),
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<ITenantMemberService>(),
            Mock.Of<IMemberInviteService>(),
            Mock.Of<ITenantCreationInviteService>(),
            Mock.Of<ITenantRepository>(),
            new SignInCompletion(Mock.Of<ITotpService>(), Mock.Of<ITenantMemberService>(),
                Mock.Of<ISessionService>(), _subjects.Object, Mock.Of<IAuthAuditService>()),
            new NoProviderGrants(),
            _relaySignIn.Object,
            PendingIdentityLinks.OfferingNothing(),
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = "night.example" }),
            NullLogger<OidcAuthService>.Instance);

        _controller = new OidcController(
            auth,
            providers,
            _subjects.Object,
            Mock.Of<IAuthAuditService>(),
            Mock.Of<ITenantMemberService>(),
            new RecoverySession(Mock.Of<INocturneDbContextFactory>(), Mock.Of<ILoginCodeService>(), Mock.Of<ITenantMemberService>(), Options.Create(new OidcOptions()), Mock.Of<IPendingIdentityLinkRepository>(), NullLogger<RecoverySession>.Instance),
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = "night.example" }),
            NullLogger<OidcController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        AddRelayRow(["google", "github", "discord", "myspace"]);
        Offer(_clientId);
    }

    public void Dispose() => _db.Dispose();

    private void Offer(string? clientId, bool grace = false) =>
        _relaySignIn.Setup(r => r.OfferAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(clientId is null ? null : new RelaySignInClient(RelayIssuer, clientId, grace));

    /// <summary>Someone who signs in through the relay with <paramref name="upstream"/>, issued to <paramref name="clientId"/>.</summary>
    private void AddRelayIdentity(string? upstream, string? clientId = null)
    {
        using var db = _db.CreateContext();
        var subject = Guid.CreateVersion7();
        db.Subjects.Add(new SubjectEntity { Id = subject, Name = "relay member" });
        db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(), SubjectId = subject, ProviderId = _relay, OidcSubjectId = $"pairwise-{subject:N}",
            Issuer = RelayIssuer, ClientId = clientId ?? _clientId, UpstreamProvider = upstream, LinkedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    private void AddRelayRow(List<string>? idps)
    {
        using var db = _db.CreateContext();
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = _relay, Name = "Nocturne Relay", IssuerUrl = RelayIssuer, ClientId = _clientId, IsEnabled = true,
            ProviderType = OidcProvider.NocturneRelayType, DisplayOrder = int.MaxValue,
            DiscoveryDocumentJson = JsonSerializer.Serialize(new OidcDiscoveryDocument
            {
                Issuer = RelayIssuer,
                AuthorizationEndpoint = RelayIssuer + "/authorize",
                TokenEndpoint = RelayIssuer + "/token",
                IdpsSupported = idps,
            }),
            DiscoveryCachedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    private void SetRelayIdps(List<string>? idps)
    {
        using var db = _db.CreateContext();
        db.OidcProviders.Remove(db.OidcProviders.Single(p => p.Id == _relay));
        db.SaveChanges();
        AddRelayRow(idps);
    }

    private Guid AddDirectProvider(
        string name, OidcProviderType type, string issuer, string? authorizationEndpoint = null, OidcDiscoveryDocument? discovery = null)
    {
        using var db = _db.CreateContext();
        var id = Guid.CreateVersion7();
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = id, Name = name, IssuerUrl = issuer, ClientId = "direct", IsEnabled = true,
            DiscoveryDocumentJson = discovery is null ? null : JsonSerializer.Serialize(discovery),
            DiscoveryCachedAt = discovery is null ? null : DateTime.UtcNow,
            ProviderType = type == OidcProviderType.OAuth2 ? "oauth2" : "oidc",
            OAuth2SettingsJson = authorizationEndpoint is null
                ? null
                : JsonSerializer.Serialize(new OAuth2ProviderSettings
                {
                    AuthorizationEndpoint = authorizationEndpoint,
                    TokenEndpoint = authorizationEndpoint + "/token",
                    UserInfoEndpoint = authorizationEndpoint + "/user",
                }),
        });
        db.SaveChanges();
        return id;
    }

    private async Task<List<OidcProviderInfo>> ChoicesAsync() =>
        (await _controller.GetProviders()).Result.Should().BeOfType<OkObjectResult>()
            .Subject.Value.Should().BeAssignableTo<List<OidcProviderInfo>>().Subject;

    private static string? Idp(IActionResult result) =>
        HttpUtility.ParseQueryString(new Uri(result.Should().BeOfType<RedirectResult>().Subject.Url).Query)["idp"];

    private static void ShouldBeRefused(IActionResult result) =>
        result.Should().BeOfType<ObjectResult>().Subject.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

    [Fact]
    public async Task The_relay_is_one_choice_for_each_upstream_it_lists_that_this_instance_knows()
    {
        var choices = await ChoicesAsync();

        choices.Select(c => (c.Id, c.Name, c.Upstream, c.IsNocturneRelay)).Should().Equal(
            (_relay, "Google", "google", true),
            (_relay, "GitHub", "github", true),
            (_relay, "Discord", "discord", true));
    }

    [Fact]
    public async Task An_upstream_a_direct_provider_signs_in_with_is_offered_only_through_the_direct_one()
    {
        AddDirectProvider("GitHub", OidcProviderType.OAuth2, "https://github.com", "https://github.com/login/oauth/authorize");
        AddDirectProvider("Google Workspace", OidcProviderType.Oidc, "https://accounts.google.com");

        var choices = await ChoicesAsync();

        choices.Where(c => c.IsNocturneRelay).Select(c => c.Upstream).Should().Equal("discord");
        choices.Where(c => !c.IsNocturneRelay).Select(c => c.Name).Should().BeEquivalentTo("GitHub", "Google Workspace");
    }

    [Fact]
    public async Task An_upstream_someone_signs_in_with_through_the_relay_stays_a_choice_beside_the_direct_one()
    {
        AddDirectProvider("GitHub", OidcProviderType.OAuth2, "https://github.com", "https://github.com/login/oauth/authorize");
        AddDirectProvider("Google Workspace", OidcProviderType.Oidc, "https://accounts.google.com");
        AddRelayIdentity("github");
        AddRelayIdentity("google", clientId: Guid.NewGuid().ToString("D"));

        var choices = await ChoicesAsync();

        choices.Where(c => c.IsNocturneRelay).Select(c => (c.Upstream, c.BesideDirect)).Should().Equal(
            ("github", true), ("discord", false));
    }

    [Fact]
    public async Task A_relay_identity_that_recorded_no_upstream_keeps_every_upstream_a_choice()
    {
        AddDirectProvider("GitHub", OidcProviderType.OAuth2, "https://github.com", "https://github.com/login/oauth/authorize");
        AddRelayIdentity(upstream: null);

        (await ChoicesAsync()).Where(c => c.IsNocturneRelay).Select(c => c.Upstream).Should().Equal(
            "google", "github", "discord");
    }

    [Fact]
    public async Task A_direct_Microsoft_provider_for_one_tenant_leaves_the_relays_Microsoft_a_choice()
    {
        SetRelayIdps(["microsoft"]);
        AddDirectProvider("Contoso", OidcProviderType.Oidc, "https://login.microsoftonline.com/0e4f6b7a-0000-4000-8000-000000000001/v2.0");

        (await ChoicesAsync()).Where(c => c.IsNocturneRelay).Select(c => (c.Upstream, c.BesideDirect)).Should().Equal(
            ("microsoft", true));
    }

    [Theory]
    [InlineData("common")]
    [InlineData("consumers")]
    public async Task A_direct_Microsoft_provider_for_every_account_is_the_only_Microsoft_choice(string tenant)
    {
        SetRelayIdps(["microsoft"]);
        AddDirectProvider("Microsoft", OidcProviderType.Oidc, $"https://login.microsoftonline.com/{tenant}/v2.0");

        (await ChoicesAsync()).Should().NotContain(c => c.IsNocturneRelay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_relay_choice_says_whether_the_plan_is_in_grace(bool grace)
    {
        Offer(_clientId, grace);

        (await ChoicesAsync()).Should().AllSatisfy(c => c.AdmitsOnlyKnownAccounts.Should().Be(grace));
    }

    [Fact]
    public async Task While_the_relay_lists_no_upstreams_it_is_one_choice_that_leads_to_its_chooser()
    {
        SetRelayIdps(null);

        var choices = await ChoicesAsync();

        choices.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Id = _relay, Name = "Nocturne Relay", Upstream = (string?)null, IsNocturneRelay = true });
        Idp(await _controller.Login(_relay)).Should().BeNull();
    }

    [Fact]
    public async Task A_choice_sends_the_relay_straight_to_its_upstream()
    {
        Idp(await _controller.Login(_relay, upstream: "github")).Should().Be("github");
    }

    [Fact]
    public async Task A_link_through_a_choice_sends_the_relay_straight_to_its_upstream()
    {
        _controller.ControllerContext.HttpContext = new DefaultHttpContext
        {
            RequestServices = TestRequestServices.Build(clamped: false, s => s.AddActiveSubjects()),
        };
        _controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = Guid.NewGuid(),
            SessionId = LiveSession.Id,
        };

        Idp(await _controller.Link(_relay, "/settings/account", upstream: "discord")).Should().Be("discord");
    }

    [Theory]
    [InlineData("microsoft")]
    [InlineData("myspace")]
    public async Task An_upstream_the_relay_does_not_list_or_this_instance_does_not_know_is_refused(string upstream)
    {
        ShouldBeRefused(await _controller.Login(_relay, upstream: upstream));
    }

    [Fact]
    public async Task An_upstream_on_another_provider_is_refused_even_when_its_document_lists_it()
    {
        var acme = AddDirectProvider("Acme ID", OidcProviderType.Oidc, "https://id.acme.example", discovery: new OidcDiscoveryDocument
        {
            Issuer = "https://id.acme.example",
            AuthorizationEndpoint = "https://id.acme.example/authorize",
            TokenEndpoint = "https://id.acme.example/token",
            IdpsSupported = ["github"],
        });

        Idp(await _controller.Login(acme)).Should().BeNull("the provider starts a sign-in");
        ShouldBeRefused(await _controller.Login(acme, upstream: "github"));
    }

    [Fact]
    public async Task Once_the_plan_no_longer_includes_relay_sign_in_no_choice_is_listed_and_a_start_is_refused()
    {
        Offer(null);

        (await ChoicesAsync()).Should().BeEmpty();
        ShouldBeRefused(await _controller.Login(_relay, upstream: "github"));
        ShouldBeRefused(await _controller.Login(_relay));
    }
}
