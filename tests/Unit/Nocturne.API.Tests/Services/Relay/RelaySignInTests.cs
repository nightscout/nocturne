using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Moq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// Whether this instance offers sign-in through Nocturne Relay, the client assertion it
/// authenticates to the broker with, the ID token signature check, and the relay row it keeps.
/// </summary>
[Trait("Category", "Unit")]
public class RelaySignInTests : IAsyncLifetime
{
    private readonly RelayRig _rig = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _rig.DisposeAsync();

    [Fact]
    public async Task AConnectedInstanceWhosePlanNamesSignInOffersItAsTheLowercaseInstanceId()
    {
        var instanceId = await _rig.ConnectAsync();

        var offer = await _rig.SignIn.OfferAsync(CancellationToken.None);

        offer.Should().NotBeNull();
        offer!.Issuer.Should().Be(FakeRelay.Issuer + "/api/v1/signin");
        offer.ClientId.Should().Be(Guid.Parse(instanceId).ToString("D"));
        offer.ClientId.Should().Be(offer.ClientId.ToLowerInvariant());
    }

    [Fact]
    public async Task AnInstanceThatNeverConnectedOffersNothing() =>
        (await _rig.SignIn.OfferAsync(CancellationToken.None)).Should().BeNull();

    [Fact]
    public async Task AnEndedPlanOffersNothing()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Ended));

        (await _rig.SignIn.OfferAsync(CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(RelayEntitlementState.Active, false)]
    [InlineData(RelayEntitlementState.PastDue, false)]
    [InlineData(RelayEntitlementState.Grace, true)]
    public async Task OnlyAPlanInGraceOffersSignInToKnownAccountsOnly(RelayEntitlementState state, bool onlyKnown)
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(state, GraceUntil: RelayRig.Start.AddDays(7)));

        (await _rig.SignIn.OfferAsync(CancellationToken.None))!.AdmitsOnlyKnownAccounts.Should().Be(onlyKnown);
    }

    [Theory]
    [InlineData(new[] { "chat" }, null, false)]
    [InlineData(new[] { "chat", "signin" }, null, true)]
    [InlineData(new[] { "signin" }, RelayProblem.KeyRefused, false)]
    [InlineData(new[] { "signin" }, RelayProblem.KeyUnreadable, false)]
    public void OnlyAPlanNamingSignInOnAKeyTheRelayHoldsOffersIt(string[] features, RelayProblem? problem, bool offered)
    {
        var instanceId = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var entitlement = new RelayEntitlement(
            "token", instanceId, "jkt", RelayEntitlementState.Active, null, null, features,
            RelayRig.Start, RelayRig.Start.AddHours(6));

        var offer = _rig.SignIn.Offer(instanceId, problem, entitlement, RelayRig.Start);

        if (offered)
            offer!.ClientId.Should().Be(instanceId.ToLowerInvariant());
        else
            offer.Should().BeNull();
    }

    [Fact]
    public void AnInstanceIdThatIsNotAGuidHasNoClientId() =>
        RelaySignIn.ClientIdOf("not-a-guid").Should().BeNull();

    [Fact]
    public async Task TheClientAssertionIsSignedByTheRelayKeyForTheBrokerAsAudience()
    {
        await _rig.ConnectAsync();
        var clientId = (await _rig.SignIn.OfferAsync(CancellationToken.None))!.ClientId;

        var assertion = await _rig.SignIn.CreateClientAssertionAsync(clientId, CancellationToken.None);

        var parts = assertion!.Split('.');
        var header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!;
        header["alg"]!.GetValue<string>().Should().Be("ES256");
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!;
        claims["iss"]!.GetValue<string>().Should().Be(clientId);
        claims["sub"]!.GetValue<string>().Should().Be(clientId);
        claims["aud"]!.GetValue<string>().Should().Be(_rig.SignIn.Issuer);
        claims["jti"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        claims["exp"]!.GetValue<long>().Should().BeGreaterThan(claims["iat"]!.GetValue<long>());

        var key = _rig.Store.Current.Key!;
        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Base64Url.DecodeFromChars(key.PublicJwk.X), Y = Base64Url.DecodeFromChars(key.PublicJwk.Y) },
        });
        ecdsa.VerifyData(
                Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256)
            .Should().BeTrue();
    }

    [Fact]
    public async Task NoAssertionIsMadeForAClientIdThatIsNotTheInstancesNow()
    {
        var instanceId = await _rig.ConnectAsync();

        (await _rig.SignIn.CreateClientAssertionAsync(instanceId.ToUpperInvariant(), CancellationToken.None)).Should().BeNull();
        (await _rig.SignIn.CreateClientAssertionAsync(Guid.NewGuid().ToString("D"), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task OnlyATokenARelayKeySignedAsAJwtPassesTheSignatureCheck()
    {
        var instanceId = await _rig.ConnectAsync();
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        (await _rig.SignIn.IsSignedByRelayAsync(_rig.Relay.Mint(instanceId, "jkt", type: "JWT"), CancellationToken.None))
            .Should().BeTrue();
        (await _rig.SignIn.IsSignedByRelayAsync(
                _rig.Relay.Mint(instanceId, "jkt", type: "JWT", signWith: stranger), CancellationToken.None))
            .Should().BeFalse();
        (await _rig.SignIn.IsSignedByRelayAsync(_rig.Relay.Mint(instanceId, "jkt"), CancellationToken.None))
            .Should().BeFalse("an entitlement is not an ID token");
    }

    [Fact]
    public async Task TheRelayRowFollowsTheOfferAndIsWrittenOnlyWhenItChanges()
    {
        var instanceId = await _rig.ConnectAsync();
        var clientId = Guid.Parse(instanceId).ToString("D");

        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);

        _rig.Providers.Verify(
            p => p.SaveNocturneRelayAsync(_rig.SignIn.Issuer, clientId, true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);

        await _rig.Store.MarkKeyRefusedAsync(_rig.Store.Current.Key!.Thumbprint, CancellationToken.None);
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);

        _rig.Providers.Verify(
            p => p.SaveNocturneRelayAsync(_rig.SignIn.Issuer, clientId, false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }
    [Fact]
    public async Task AfterTheBaseDomainChangesSignInIsOffNowhereTheRelayCannotReturnPeopleTo()
    {
        var instanceId = await _rig.ConnectAsync();
        var clientId = Guid.Parse(instanceId).ToString("D");
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);

        _rig.BaseDomain.BaseDomain = "moved.example";

        (await _rig.SignIn.OfferAsync(CancellationToken.None)).Should().BeNull();
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        _rig.Providers.Verify(
            p => p.SaveNocturneRelayAsync(_rig.SignIn.Issuer, clientId, false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
        (await _rig.Status.GetAsync(CancellationToken.None)).OriginChanged.Should().BeTrue();
    }

    [Fact]
    public async Task AtTheAddressItConnectedFromTheStatusNamesNoChangedOrigin()
    {
        await _rig.ConnectAsync();

        _rig.Store.Current.Origin.Should().Be("https://night.example");
        (await _rig.Status.GetAsync(CancellationToken.None)).OriginChanged.Should().BeFalse();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("https://night.example", true)]
    [InlineData("https://other.example", false)]
    public void OnlyTheRegisteredOriginMatchesOrARegistrationThatStoredNone(string? registered, bool matches) =>
        RelaySignIn.OriginMatches(registered, _rig.BaseDomain).Should().Be(matches);

    [Fact]
    public async Task OnceForgottenTheRelayRowIsWrittenAgain()
    {
        var instanceId = await _rig.ConnectAsync();
        var clientId = Guid.Parse(instanceId).ToString("D");

        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        _rig.SignIn.ForgetSaved();
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);

        _rig.Providers.Verify(
            p => p.SaveNocturneRelayAsync(_rig.SignIn.Issuer, clientId, true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task TheStatusCountsThePeopleWhoSignInOnlyThroughTheRelay()
    {
        await _rig.ConnectAsync();
        var relayRow = Guid.NewGuid();
        _rig.Providers.Setup(p => p.FindNocturneRelayAsync(_rig.SignIn.Issuer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Row(relayRow, OidcProvider.NocturneRelayType));
        _rig.Subjects.Setup(s => s.CountStrandedByProviderAsync(relayRow, It.IsAny<CancellationToken>())).ReturnsAsync(3);

        (await _rig.Status.GetAsync(CancellationToken.None)).SignInOnlyWayIn.Should().Be(3);
    }

    [Fact]
    public async Task WithoutARelayRowTheStatusCountsNobody()
    {
        await _rig.ConnectAsync();
        _rig.Subjects.Setup(s => s.CountStrandedByProviderAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(3);

        (await _rig.Status.GetAsync(CancellationToken.None)).SignInOnlyWayIn.Should().Be(0);
    }

    [Fact]
    public async Task TurnedOffSignInIsNotOfferedAndTheRelayRowIsDisabledUntilItIsOnAgain()
    {
        var instanceId = await _rig.ConnectAsync();
        var clientId = Guid.Parse(instanceId).ToString("D");
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);

        _rig.SignInSwitch.On = false;

        (await _rig.SignIn.OfferAsync(CancellationToken.None)).Should().BeNull();
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        _rig.Providers.Verify(
            p => p.SaveNocturneRelayAsync(_rig.SignIn.Issuer, clientId, false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
        (await _rig.Status.GetAsync(CancellationToken.None)).SignInSwitchOn.Should().BeFalse();
        _rig.Store.Current.IsConnected.Should().BeTrue("the relay keeps serving everything else");

        _rig.SignInSwitch.On = true;

        (await _rig.SignIn.OfferAsync(CancellationToken.None))!.ClientId.Should().Be(clientId);
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        _rig.Providers.Verify(
            p => p.SaveNocturneRelayAsync(_rig.SignIn.Issuer, clientId, true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task TheAdministratorsSwitchWritesTheRelayRowAtOnce()
    {
        var clientId = Guid.Parse(await _rig.ConnectAsync()).ToString("D");
        var controller = new RelayAdminController(_rig.Status, _rig.Connector, _rig.SignInSwitch, _rig.SignIn, _rig.PlanCheck, _rig.Store)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        (await controller.SetRelaySignIn(new RelaySignInSwitchRequest { On = false }, CancellationToken.None))
            .Should().BeOfType<NoContentResult>();

        _rig.SignInSwitch.On.Should().BeFalse();
        _rig.Providers.Verify(
            p => p.SaveNocturneRelayAsync(_rig.SignIn.Issuer, clientId, false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task WhileSignInIsOfferedTheRelaysDiscoveryIsCachedOnItsRowWithTheUpstreamsItLists()
    {
        await _rig.ConnectAsync();
        var relayRow = Guid.NewGuid();
        _rig.Providers.Setup(p => p.FindNocturneRelayAsync(_rig.SignIn.Issuer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Row(relayRow, OidcProvider.NocturneRelayType));
        string? cached = null;
        _rig.Providers
            .Setup(p => p.CacheDiscoveryDocumentAsync(relayRow, _rig.SignIn.Issuer, It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, string _, string json, DateTime _, CancellationToken _) => cached = json)
            .ReturnsAsync(true);

        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);

        _rig.Discovery.Requests.Should().ContainSingle()
            .Which.Should().Be(new Uri(_rig.SignIn.Issuer + "/.well-known/openid-configuration"));
        System.Text.Json.JsonSerializer.Deserialize<OidcDiscoveryDocument>(cached!)!.IdpsSupported
            .Should().Equal("github", "discord");
    }

    [Fact]
    public async Task TheRelaysDiscoveryIsReadAgainHourlyAndAfterAFailureSooner()
    {
        await _rig.ConnectAsync();
        _rig.Providers.Setup(p => p.FindNocturneRelayAsync(_rig.SignIn.Issuer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Row(Guid.NewGuid(), OidcProvider.NocturneRelayType));
        _rig.Discovery.Body = null;

        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        _rig.Discovery.Requests.Should().HaveCount(1, "a failed read waits before it is tried again");

        _rig.Discovery.Body = """{"issuer":"x","idps_supported":["github"]}""";
        _rig.Time.Advance(RelaySignIn.DiscoveryRetry);
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        _rig.Discovery.Requests.Should().HaveCount(2);
        _rig.Providers.Verify(
            p => p.CacheDiscoveryDocumentAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);

        _rig.Time.Advance(RelaySignIn.DiscoveryRefresh);
        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);
        _rig.Discovery.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task WhileSignInIsNotOfferedTheRelaysDiscoveryIsNotRead()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Ended));
        _rig.Providers.Setup(p => p.FindNocturneRelayAsync(_rig.SignIn.Issuer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Row(Guid.NewGuid(), OidcProvider.NocturneRelayType));

        await _rig.SignIn.ReconcileProviderAsync(_rig.Store.Current, CancellationToken.None);

        _rig.Discovery.Requests.Should().BeEmpty();
    }

    private OidcProviderRecord Row(Guid id, string type) => new(
        id, "Nocturne Relay", type, null, _rig.SignIn.Issuer, "client", null, null, null, ["openid"], "{}", [],
        true, 0, null, null, DateTime.UtcNow, DateTime.UtcNow);
}
