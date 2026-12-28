using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Services.Relay;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The relayed Discord sign-ins (wire protocol v1.4 section 7): the authorization request and what
/// stops it, and the checks on the claim the relay returns.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayDiscordLinksTests : IAsyncLifetime
{
    private const string State = "1765900000.n0nce.s1g";
    private const string ReturnTo = "https://dana.night.example/auth/bot/discord/finalize";

    private readonly RelayRig _rig = new();
    private string _instanceId = null!;

    public async Task InitializeAsync()
    {
        _instanceId = await _rig.ConnectAsync();
        _rig.DiscordStore.Record = new RelayDiscordRecord("1100000000000000001", "K7Q2.M9XD");
    }

    public async Task DisposeAsync() => await _rig.DisposeAsync();

    [Fact]
    public async Task TheAuthorizationIsASignedRequestWithTheEntitlement()
    {
        var outcome = await _rig.Links.AuthorizeAsync(RelayDiscordPurposes.Link, ReturnTo, State, CancellationToken.None);

        outcome.Error.Should().BeNull();
        outcome.Url.Should().StartWith("https://discord.com/oauth2/authorize?purpose=link&state=");
        var request = _rig.Relay.Requests.Single(r => r.Path == RelayProtocol.DiscordAuthorizePath);
        request.Headers.Should().ContainKey("DPoP");
        request.Headers["Authorization"].Should().StartWith("DPoP ");
        JsonNode.Parse(request.Body)!.ToJsonString().Should().Be(
            $$"""{"purpose":"link","return_to":"{{ReturnTo}}","state":"{{State}}"}""");
    }

    [Theory]
    [InlineData("http://discord.com/oauth2/authorize")]
    [InlineData("https://discord.com.night.example/oauth2/authorize")]
    [InlineData("https://night.example/discord.com")]
    [InlineData("https://discord.com@night.example/oauth2/authorize")]
    [InlineData("https://discord.com:8443/oauth2/authorize")]
    [InlineData("javascript:discord.com")]
    [InlineData("/oauth2/authorize")]
    public async Task AnAddressThatIsNotDiscordsIsNotHandedOn(string address)
    {
        _rig.Relay.DiscordAuthorizeAddress = address;

        var outcome = await _rig.Links.AuthorizeAsync(RelayDiscordPurposes.Link, ReturnTo, State, CancellationToken.None);

        outcome.Url.Should().BeNull();
        outcome.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task NoAuthorizationIsAskedForWhenTheRelayOffersNoDiscord()
    {
        _rig.DiscordStore.Record = RelayDiscordRecord.None;

        var outcome = await _rig.Links.AuthorizeAsync(RelayDiscordPurposes.Link, ReturnTo, State, CancellationToken.None);

        outcome.Error.Should().Be(RelayDiscordAuthorizeOutcome.NotOffered);
        _rig.Relay.Requests.Should().NotContain(r => r.Path == RelayProtocol.DiscordAuthorizePath);
    }

    [Fact]
    public async Task NoAuthorizationIsAskedForWithoutACurrentPlanToken()
    {
        _rig.Time.Advance(TimeSpan.FromHours(7));

        var outcome = await _rig.Links.AuthorizeAsync(RelayDiscordPurposes.Install, ReturnTo, State, CancellationToken.None);

        outcome.Error.Should().Be(RelayDiscordAuthorizeOutcome.PlanEnded);
    }

    [Fact]
    public async Task AnEntitlementTheRelayNoLongerTakesIsFetchedAgainOnce()
    {
        _rig.Relay.Refusals.Enqueue((HttpStatusCode.Unauthorized, RelayProtocol.Errors.InvalidToken, null));

        var outcome = await _rig.Links.AuthorizeAsync(RelayDiscordPurposes.Link, ReturnTo, State, CancellationToken.None);

        outcome.Url.Should().NotBeNull();
        _rig.Relay.Requests.Count(r => r.Path == RelayProtocol.DiscordAuthorizePath).Should().Be(2);
        _rig.Relay.Requests.Should().Contain(r => r.Path == RelayProtocol.EntitlementPath);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "limit_reached", "limit_reached")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_return_to", "invalid_return_to")]
    [InlineData(HttpStatusCode.Forbidden, "entitlement_ended", RelayDiscordAuthorizeOutcome.PlanEnded)]
    [InlineData(HttpStatusCode.NotFound, "unsupported", RelayDiscordAuthorizeOutcome.NotOffered)]
    public async Task TheRelaysRefusalIsReturned(HttpStatusCode status, string error, string expected)
    {
        _rig.Relay.Refusals.Enqueue((status, error, null));

        var outcome = await _rig.Links.AuthorizeAsync(RelayDiscordPurposes.Link, ReturnTo, State, CancellationToken.None);

        outcome.Error.Should().Be(expected);
    }

    [Fact]
    public async Task ARelayThatCannotBeReachedIsSaidSo()
    {
        _rig.Relay.Unreachable = true;

        var outcome = await _rig.Links.AuthorizeAsync(RelayDiscordPurposes.Link, ReturnTo, State, CancellationToken.None);

        outcome.Error.Should().Be(RelayDiscordAuthorizeOutcome.Unreachable);
    }

    [Fact]
    public async Task ALinkClaimNamesTheDiscordUser()
    {
        var claim = await _rig.Links.ReadClaimAsync(
            _rig.Relay.MintLinkClaim(_instanceId, state: State), State, CancellationToken.None);

        claim.Should().NotBeNull();
        claim!.Purpose.Should().Be(RelayDiscordPurposes.Link);
        claim.UserId.Should().Be("123456789012345678");
        claim.Username.Should().Be("dana");
        claim.ExpiresAt.Should().Be(_rig.Time.GetUtcNow().AddMinutes(15));
    }

    [Fact]
    public async Task AnInstallClaimNamesTheServer()
    {
        var claim = await _rig.Links.ReadClaimAsync(
            _rig.Relay.MintLinkClaim(_instanceId, purpose: "install", sub: null, username: null, guildId: "77", state: State),
            State, CancellationToken.None);

        claim!.GuildId.Should().Be("77");
        claim.UserId.Should().BeNull();
    }

    [Fact]
    public async Task AClaimSignedWithANewKeyIsReadAfterTheKeysAreFetchedAgain()
    {
        _rig.Relay.RotateSigningKey();
        _rig.Time.Advance(TimeSpan.FromMinutes(2));

        var claim = await _rig.Links.ReadClaimAsync(
            _rig.Relay.MintLinkClaim(_instanceId, state: State), State, CancellationToken.None);

        claim.Should().NotBeNull();
    }

    private static readonly Dictionary<string, Func<FakeRelay, string, string>> WrongClaimMints = new()
    {
        { "for another instance", (relay, _) => relay.MintLinkClaim(Guid.NewGuid().ToString(), state: State) },
        { "for another flow", (relay, id) => relay.MintLinkClaim(id, state: "other") },
        { "with no state", (relay, id) => relay.MintLinkClaim(id) },
        { "from another issuer", (relay, id) => relay.MintLinkClaim(id, state: State, issuer: "https://elsewhere.test") },
        { "of another type", (relay, id) => relay.MintLinkClaim(id, state: State, type: RelayProtocol.EntitlementType) },
        { "expired", (relay, id) => relay.MintLinkClaim(id, state: State, issuedAt: RelayRig.Start.AddMinutes(-16)) },
        { "lasting too long", (relay, id) => relay.MintLinkClaim(id, state: State, lifetime: TimeSpan.FromDays(1)) },
        { "of another purpose", (relay, id) => relay.MintLinkClaim(id, purpose: "admin", state: State) },
        { "naming no user", (relay, id) => relay.MintLinkClaim(id, sub: "dana", state: State) },
        { "tampered", (relay, id) => Tamper(relay.MintLinkClaim(id, state: State)) },
    };

    public static TheoryData<string> WrongClaims => [.. WrongClaimMints.Keys];

    [Theory]
    [MemberData(nameof(WrongClaims))]
    public async Task AClaimNotMadeForThisFlowIsRefused(string why)
    {
        var token = WrongClaimMints[why](_rig.Relay, _instanceId);

        (await _rig.Links.ReadClaimAsync(token, State, CancellationToken.None)).Should().BeNull(why);
    }

    [Fact]
    public async Task ALinkClaimIsKeptAsTheProofUntilItExpires()
    {
        var token = _rig.Relay.MintLinkClaim(_instanceId, state: State, lifetime: TimeSpan.FromMinutes(5));
        var claim = await _rig.Links.ReadClaimAsync(token, State, CancellationToken.None);

        await _rig.Links.KeepProofAsync(token, claim!, CancellationToken.None);

        var proof = _rig.DiscordStore.Proofs.Should().ContainSingle().Subject;
        proof.UserId.Should().Be("123456789012345678");
        proof.Proof.Should().Be(token);
        proof.ExpiresAt.Should().Be(claim!.ExpiresAt);
    }

    [Fact]
    public async Task AnInstallClaimKeepsNoProof()
    {
        var token = _rig.Relay.MintLinkClaim(_instanceId, purpose: "install", sub: null, guildId: "77", state: State);
        var claim = await _rig.Links.ReadClaimAsync(token, State, CancellationToken.None);

        await _rig.Links.KeepProofAsync(token, claim!, CancellationToken.None);

        _rig.DiscordStore.Proofs.Should().BeEmpty();
    }

    private static string Tamper(string token)
    {
        var parts = token.Split('.');
        var payload = System.Text.Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]))
            .Replace("123456789012345678", "999999999999999999");
        return $"{parts[0]}.{System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(payload))}.{parts[2]}";
    }
}
