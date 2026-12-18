using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;

namespace Nocturne.API.Tests.Services.Relay;

[Trait("Category", "Unit")]
public class RelayJoseTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AProofCarriesThePublicKeyTheMethodAndTheTargetWithoutItsQuery()
    {
        var key = RelayKey.Generate();
        var relay = new FakeRelay(new FakeTimeProvider(Now));

        var proof = RelayJose.CreateProof(key, "post", new Uri("https://relay.test/api/v1/instances/token?x=1#y"), Now);

        relay.VerifyProof(proof, "POST", new Uri("https://relay.test/api/v1/instances/token"), accessToken: null)
            .Should().Be(key.Thumbprint, "the relay finds the instance by the thumbprint of the proof's jwk");
    }

    [Fact]
    public void AProofBindsTheEntitlementTokenItTravelsWith()
    {
        var key = RelayKey.Generate();
        var relay = new FakeRelay(new FakeTimeProvider(Now));

        var proof = RelayJose.CreateProof(key, "DELETE", new Uri("https://relay.test/api/v1/instance"), Now, "a.b.c");

        relay.VerifyProof(proof, "DELETE", new Uri("https://relay.test/api/v1/instance"), "a.b.c");
    }

    [Fact]
    public void TheSocketProofNamesTheHttpsFormOfTheSocketAddress()
    {
        RelayJose.HtuOf(new Uri("wss://relay.test/api/v1/instance/socket")).Should().Be("https://relay.test/api/v1/instance/socket");
        RelayJose.HtuOf(new Uri("wss://relay.test:8443/api/v1/instance/socket")).Should().Be("https://relay.test:8443/api/v1/instance/socket");
    }

    [Fact]
    public void EveryProofHasItsOwnId()
    {
        var key = RelayKey.Generate();
        var target = new Uri("https://relay.test/api/v1/instance/entitlement");

        Jti(RelayJose.CreateProof(key, "GET", target, Now)).Should().NotBe(Jti(RelayJose.CreateProof(key, "GET", target, Now)));
    }

    [Fact]
    public void AStoredKeyReadsBackAsTheSameKey()
    {
        var key = RelayKey.Generate();

        var read = RelayKey.FromPrivateKey(key.Pkcs8PrivateKey);

        read.Thumbprint.Should().Be(key.Thumbprint);
        read.PublicJwk.Should().Be(key.PublicJwk);
        FakeRelay.Thumbprint(key.PublicJwk.X, key.PublicJwk.Y).Should().Be(key.Thumbprint);
    }

    [Fact]
    public void AKeySetKeepsOnlyP256SigningKeys()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = ec.ExportParameters(false).Q;
        var x = Base64Url.EncodeToString(q.X);
        var y = Base64Url.EncodeToString(q.Y);

        var keys = RelayJose.ReadKeySet($$"""
            {"keys":[
              {"kty":"EC","crv":"P-256","kid":"good","x":"{{x}}","y":"{{y}}"},
              {"kty":"EC","crv":"P-256","kid":"enc","use":"enc","x":"{{x}}","y":"{{y}}"},
              {"kty":"RSA","kid":"rsa","n":"AQAB","e":"AQAB"},
              {"kty":"EC","crv":"P-256","kid":"off-curve","x":"{{x}}","y":"{{x}}"}
            ]}
            """);

        keys.Keys.Should().BeEquivalentTo(["good"]);
    }

    private static string Jti(string proof) =>
        JsonNode.Parse(Base64Url.DecodeFromChars(proof.Split('.')[1]))!["jti"]!.GetValue<string>();
}

[Trait("Category", "Unit")]
public class RelayEntitlementTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
    private const string Instance = "inst-1";

    private readonly FakeRelay _relay = new(new FakeTimeProvider(Now));
    private readonly RelayKey _key = RelayKey.Generate();

    private IReadOnlyDictionary<string, RelayPublicJwk> Keys => RelayJose.ReadKeySet(_relay.KeySet());

    private (bool Accepted, RelayEntitlement.Refusal Refusal) Accept(string token, string? thumbprint = null)
    {
        var accepted = RelayEntitlement.TryAccept(
            token, Keys, FakeRelay.Issuer, Instance, thumbprint ?? _key.Thumbprint, Now, out _, out var refusal);
        return (accepted, refusal);
    }

    [Fact]
    public void ATokenTheRelaySignedForThisInstanceAndKeyIsAccepted()
    {
        var token = _relay.Mint(Instance, _key.Thumbprint, new FakeRelay.TokenShape(
            RelayEntitlementState.Grace, Now.AddDays(-2), Now.AddDays(12)));

        RelayEntitlement.TryAccept(token, Keys, FakeRelay.Issuer, Instance, _key.Thumbprint, Now, out var entitlement, out _)
            .Should().BeTrue();

        entitlement!.State.Should().Be(RelayEntitlementState.Grace);
        entitlement.GraceUntil.Should().Be(DateTimeOffset.FromUnixTimeSeconds(Now.AddDays(12).ToUnixTimeSeconds()));
        entitlement.Features.Should().Contain("chat");
        entitlement.ExpiresAt.Should().Be(Now.AddHours(6));
    }

    [Fact]
    public void ATokenForAnotherInstanceIsRefused() =>
        RelayEntitlement.TryAccept(_relay.Mint("inst-2", _key.Thumbprint), Keys, FakeRelay.Issuer, Instance, _key.Thumbprint, Now, out _, out _)
            .Should().BeFalse();

    [Fact]
    public void ATokenBoundToAnotherKeyIsRefused() =>
        Accept(_relay.Mint(Instance, RelayKey.Generate().Thumbprint)).Accepted.Should().BeFalse();

    [Fact]
    public void ATokenFromAnotherIssuerIsRefused() =>
        Accept(_relay.Mint(Instance, _key.Thumbprint, issuer: "https://elsewhere.test")).Accepted.Should().BeFalse();

    [Fact]
    public void AnExpiredTokenIsRefused() =>
        Accept(_relay.Mint(Instance, _key.Thumbprint, issuedAt: Now.AddHours(-7))).Accepted.Should().BeFalse();

    [Fact]
    public void ATokenIssuedInTheFutureIsRefused() =>
        Accept(_relay.Mint(Instance, _key.Thumbprint, issuedAt: Now.AddMinutes(5))).Accepted.Should().BeFalse();

    [Fact]
    public void ATokenOfAnotherTypeIsRefused() =>
        Accept(_relay.Mint(Instance, _key.Thumbprint, type: "JWT")).Accepted.Should().BeFalse();

    [Fact]
    public void ATokenWithAStateThisInstanceDoesNotKnowIsRefused() =>
        Accept(_relay.Mint(Instance, _key.Thumbprint, state: "paused")).Accepted.Should().BeFalse();

    [Fact]
    public void ATokenSignedByAnotherKeyUnderTheRelaysKeyIdIsRefused()
    {
        using var forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        Accept(_relay.Mint(Instance, _key.Thumbprint, signWith: forger))
            .Should().Be((false, RelayEntitlement.Refusal.Invalid));
    }

    [Fact]
    public void ATokenUnderAKeyIdTheInstanceHasNotSeenAsksForTheKeysAgain() =>
        Accept(_relay.Mint(Instance, _key.Thumbprint, keyId: "relay-2027-01"))
            .Should().Be((false, RelayEntitlement.Refusal.UnknownSigningKey));

    [Fact]
    public void ATamperedTokenIsRefused()
    {
        var token = _relay.Mint(Instance, _key.Thumbprint, new FakeRelay.TokenShape(RelayEntitlementState.Ended));
        var parts = token.Split('.');
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!.AsObject();
        claims["state"] = "active";
        var tampered = $"{parts[0]}.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims.ToJsonString()))}.{parts[2]}";

        Accept(tampered).Accepted.Should().BeFalse();
    }

    [Theory]
    [InlineData(RelayEntitlementState.Active, true)]
    [InlineData(RelayEntitlementState.PastDue, true)]
    [InlineData(RelayEntitlementState.Grace, true)]
    [InlineData(RelayEntitlementState.Ended, false)]
    public void RelayChannelsDeliverInEveryStateButEnded(RelayEntitlementState state, bool delivers) =>
        Entitlement(new FakeRelay.TokenShape(state)).RelayDelivers(Now).Should().Be(delivers);

    [Fact]
    public void AnExpiredTokenStopsRelayDeliveryButIsNotTakenAsEnded()
    {
        var entitlement = Entitlement(new FakeRelay.TokenShape(RelayEntitlementState.Active));
        var later = Now.AddHours(6);

        entitlement.RelayDelivers(later).Should().BeFalse();
        entitlement.StateAt(later).Should().Be(RelayEntitlementState.Active);
    }

    [Fact]
    public void TheRelayStopsAtGraceUntilEvenBeforeATokenSaysEnded()
    {
        var until = Now.AddHours(1);
        var entitlement = Entitlement(new FakeRelay.TokenShape(RelayEntitlementState.Grace, GraceUntil: until));

        entitlement.RelayDelivers(until.AddSeconds(-1)).Should().BeTrue();
        entitlement.StateAt(until).Should().Be(RelayEntitlementState.Ended);
        entitlement.RelayDelivers(until).Should().BeFalse();
    }

    [Fact]
    public void OwnersAreWarnedFrom14DaysBeforeGraceEnds()
    {
        var until = Now.AddDays(20);
        var entitlement = Entitlement(new FakeRelay.TokenShape(RelayEntitlementState.Active, GraceUntil: until), lifetime: TimeSpan.FromDays(30));

        entitlement.EndingSoon(until.AddDays(-15)).Should().BeFalse();
        entitlement.EndingSoon(until.AddDays(-14)).Should().BeTrue();
        entitlement.EndingSoon(until.AddSeconds(-1)).Should().BeTrue();
        entitlement.EndingSoon(until).Should().BeFalse("by then the relay has stopped, which the banner says instead");
    }

    [Theory]
    [InlineData(RelayEntitlementState.PastDue, true)]
    [InlineData(RelayEntitlementState.Grace, true)]
    [InlineData(RelayEntitlementState.Active, false)]
    [InlineData(RelayEntitlementState.Ended, false)]
    public void AFailedPaymentAndGraceWarnWhateverTheDate(RelayEntitlementState state, bool warned) =>
        Entitlement(new FakeRelay.TokenShape(state)).EndingSoon(Now).Should().Be(warned);

    [Fact]
    public void AStoredTokenIsReadAfterItExpiresSoTheInstanceCanSaySo()
    {
        var token = _relay.Mint(Instance, _key.Thumbprint, issuedAt: Now.AddHours(-10));

        RelayEntitlement.TryReadStored(token, FakeRelay.Issuer, Instance, _key.Thumbprint, out var stored).Should().BeTrue();
        stored!.IsCurrent(Now).Should().BeFalse();
        RelayEntitlement.TryReadStored(token, FakeRelay.Issuer, Instance, RelayKey.Generate().Thumbprint, out _)
            .Should().BeFalse("a token stored for a key that was swapped since does not speak for the new one");
    }

    private RelayEntitlement Entitlement(FakeRelay.TokenShape shape, TimeSpan? lifetime = null)
    {
        RelayEntitlement.TryAccept(
            _relay.Mint(Instance, _key.Thumbprint, shape, lifetime: lifetime), Keys, FakeRelay.Issuer, Instance, _key.Thumbprint, Now,
            out var entitlement, out _).Should().BeTrue();
        return entitlement!;
    }
}
