using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Models.Peers;
using Nocturne.API.Services.Peers;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Peers;

/// <summary>
/// Two Nocturne servers, each over a PostgreSQL database of its own, dealing with each other: the
/// identity document, pinning, signed requests, the operator's policy, and what survives a change of
/// key on either side.
/// </summary>
[Trait("Category", "Integration")]
public class PeerServersPostgresTests(PeerServersPostgresTests.Databases databases)
    : IClassFixture<PeerServersPostgresTests.Databases>, IAsyncLifetime
{
    private const string Path = "/api/v4/peer/people?since=2026-12-01T00%3A00%3A00Z";

    private static readonly byte[] Body = "{\"people\":[1,2,3]}"u8.ToArray();

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly PeerTestNetwork _network = new();
    private readonly List<PeerTestServer> _servers = [];

    /// <summary>The server that holds a person's site.</summary>
    private PeerTestServer _person = null!;

    /// <summary>The server a follower signs in to.</summary>
    private PeerTestServer _home = null!;

    public sealed class Databases : IAsyncLifetime
    {
        public TestDatabase Person { get; private set; } = null!;

        public TestDatabase Home { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            Person = await SharedPostgres.CreateMigratedDatabaseAsync("peer_person");
            Home = await SharedPostgres.CreateMigratedDatabaseAsync("peer_home");
        }

        public Task DisposeAsync() => Task.CompletedTask;
    }

    public async Task InitializeAsync()
    {
        foreach (var database in new[] { databases.Person, databases.Home })
        {
            await using var connection = new NpgsqlConnection(database.SuperuserConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                TRUNCATE peers, peer_keys, peer_address_rules, peer_request_nonces, peer_signing_keys, platform_policy, instance_key_check;
                """;
            await command.ExecuteNonQueryAsync();
        }

        _person = Server(databases.Person, "person.example");
        _home = Server(databases.Home, "home.example");
    }

    public async Task DisposeAsync()
    {
        foreach (var server in _servers)
            await server.DisposeAsync();
    }

    private PeerTestServer Server(
        TestDatabase database, string host, string instanceKey = PeerTestServer.FirstInstanceKey, FakeTimeProvider? clock = null)
    {
        var server = new PeerTestServer(database, host, _network, clock ?? new FakeTimeProvider(Start), instanceKey);
        _servers.Add(server);
        return server;
    }

    /// <summary>The person's server signs a request to the home server, which both have linked with.</summary>
    private async Task<string> SignedByPersonAsync()
    {
        await _home.LinkToAsync(_person);
        var home = await _person.LinkToAsync(_home);
        return await _person.SignAsync(home, "POST", Path, Body);
    }

    [Fact]
    public async Task ASecondServerReadsTheDocumentPinsTheKeyAndVerifiesASignedRequest()
    {
        var document = (await _home.FetchAsync(_person.Address)).Document!;

        document.Address.Should().Be("https://person.example");
        document.ProtocolVersions.Should().Equal(PeerProtocol.SupportedVersions);
        document.Keys.Should().ContainSingle().Which.Should().Match<PeerJwk>(k => PeerJws.IsValid(k));
        document.KeyAnnouncements.Should().BeEmpty();
        _network.ClientNames.Should().Equal(PeerHttpClient.Name);
        _network.Requests.Should().Equal(new Uri("https://person.example/.well-known/nocturne-peer"));

        var pinned = await _home.PinAsync(_person.Address, document);
        pinned.Peer!.Keys.Should().Equal(document.Keys);
        pinned.Peer.ProtocolVersion.Should().Be(1);

        var home = await _person.LinkToAsync(_home);
        var token = await _person.SignAsync(home, "POST", Path, Body);

        var verified = await _home.VerifyAsync(token, "POST", Path, Body);

        verified.Refusal.Should().BeNull();
        verified.Peer.Should().BeEquivalentTo(pinned.Peer);
    }

    [Fact]
    public async Task ARequestSignedOnAnHttpMessageVerifiesOnTheHttpRequestItArrivesAs()
    {
        await _home.LinkToAsync(_person);
        var home = await _person.LinkToAsync(_home);
        using var message = new HttpRequestMessage(HttpMethod.Post, _home.Address + Path)
        {
            Content = new ByteArrayContent(Body),
        };

        await _person.InScopeAsync(async s =>
        {
            await s.GetRequiredService<PeerRequestSigner>().SignAsync(message, home, default);
            return true;
        });

        var arrived = Arrived(message.Headers.GetValues(PeerProtocol.RequestHeader).ToArray());
        var verified = await _home.InScopeAsync(s =>
            s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(arrived, default));

        verified.Peer!.Address.Should().Be(_person.Address);
        arrived.Body.Position.Should().Be(0, "the endpoint behind the check still reads the body");
    }

    [Fact]
    public async Task ARequestIsSignedOnlyForThePeerItIsAddressedTo()
    {
        await _home.LinkToAsync(_person);
        var home = await _person.LinkToAsync(_home);
        using var elsewhere = new HttpRequestMessage(HttpMethod.Get, "https://elsewhere.example/api");

        var sign = () => _person.InScopeAsync(async s =>
        {
            await s.GetRequiredService<PeerRequestSigner>().SignAsync(elsewhere, home, default);
            return true;
        });

        await sign.Should().ThrowAsync<ArgumentException>();
        elsewhere.Headers.Contains(PeerProtocol.RequestHeader).Should().BeFalse();
    }

    [Fact]
    public async Task AnHttpRequestWithNoSignatureOrTooLargeABodyIsRefused()
    {
        var token = await SignedByPersonAsync();

        var unsigned = await _home.InScopeAsync(s =>
            s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(Arrived([]), default));
        var twice = await _home.InScopeAsync(s =>
            s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(Arrived([token, token]), default));
        var declaredLarge = Arrived([token]);
        declaredLarge.ContentLength = PeerRequestVerifier.MaxBodyBytes + 1;
        var declared = await _home.InScopeAsync(s =>
            s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(declaredLarge, default));
        var large = Arrived([token]);
        large.Body = new MemoryStream(new byte[PeerRequestVerifier.MaxBodyBytes + 1]);
        var streamed = await _home.InScopeAsync(s =>
            s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(large, default));

        unsigned.Refusal.Should().Be(PeerRequestRefusal.Malformed);
        twice.Refusal.Should().Be(PeerRequestRefusal.Malformed);
        declared.Refusal.Should().Be(PeerRequestRefusal.BodyTooLarge);
        streamed.Refusal.Should().Be(PeerRequestRefusal.BodyTooLarge);
    }

    private static HttpRequest Arrived(string[] signatures)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "POST";
        request.Path = "/api/v4/peer/people";
        request.QueryString = new QueryString("?since=2026-12-01T00%3A00%3A00Z");
        request.Body = new MemoryStream(Body);
        if (signatures.Length > 0)
            request.Headers[PeerProtocol.RequestHeader] = signatures;
        return request;
    }

    [Fact]
    public async Task AReplayedRequestIsRefusedByEveryProcessOfTheServer()
    {
        var token = await SignedByPersonAsync();
        var anotherProcess = Server(databases.Home, "home.example");

        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().BeNull();

        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.Replayed);
        (await anotherProcess.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.Replayed);
    }

    [Fact]
    public async Task TwoProcessesThatGetTheSameRequestAtOnceAcceptItOnce()
    {
        var token = await SignedByPersonAsync();
        var anotherProcess = Server(databases.Home, "home.example");
        await anotherProcess.FindAsync(_person.Address);

        var outcomes = await Task.WhenAll(
            _home.VerifyAsync(token, "POST", Path, Body),
            anotherProcess.VerifyAsync(token, "POST", Path, Body));

        outcomes.Select(o => o.Refusal).Should().BeEquivalentTo(
            new PeerRequestRefusal?[] { null, PeerRequestRefusal.Replayed });
    }

    [Fact]
    public async Task AnExpiredRequestIsRefused()
    {
        var token = await SignedByPersonAsync();

        _home.Clock.Advance(PeerProtocol.RequestLifetime + PeerProtocol.ClockSkew + TimeSpan.FromSeconds(1));

        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.Expired);
    }

    [Fact]
    public async Task ARequestIsAcceptedWhileTheTwoClocksDisagreeByLessThanTheSkew()
    {
        var late = await SignedByPersonAsync();
        _home.Clock.Advance(PeerProtocol.RequestLifetime + PeerProtocol.ClockSkew - TimeSpan.FromSeconds(1));
        (await _home.VerifyAsync(late, "POST", Path, Body)).Refusal.Should().BeNull();

        _person.Clock.Advance(PeerProtocol.RequestLifetime + 2 * PeerProtocol.ClockSkew - TimeSpan.FromSeconds(2));
        var home = (await _person.FindAsync(_home.Address)).Peer!;
        var early = await _person.SignAsync(home, "POST", Path, Body);
        (await _home.VerifyAsync(early, "POST", Path, Body)).Refusal.Should().BeNull();

        _person.Clock.Advance(TimeSpan.FromSeconds(2));
        var tooEarly = await _person.SignAsync(home, "POST", Path, Body);
        (await _home.VerifyAsync(tooEarly, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.NotYetValid);
    }

    [Fact]
    public async Task ARequestAddressedToAnotherServerIsRefused()
    {
        await _home.LinkToAsync(_person);
        var (_, thirdKey) = PeerJws.GenerateKey();
        var third = (await _person.PinAsync("https://third.example", new PeerIdentityDocument
        {
            Address = "https://third.example", ProtocolVersions = [1], Keys = [thirdKey],
        })).Peer!;

        var token = await _person.SignAsync(third, "POST", Path, Body);

        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.WrongAudience);
    }

    [Fact]
    public async Task ATamperedRequestIsRefused()
    {
        var token = await SignedByPersonAsync();
        var parts = token.Split('.');
        var claims = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[1]));
        var rewritten = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims.Replace("/people", "/secrets")));

        (await _home.VerifyAsync(token, "POST", Path, "{\"people\":[4]}"u8.ToArray()))
            .Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync(token, "POST", Path.Replace("/people", "/secrets"), Body))
            .Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync(token, "DELETE", Path, Body))
            .Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync($"{parts[0]}.{rewritten}.{parts[2]}", "POST", Path.Replace("/people", "/secrets"), Body))
            .Refusal.Should().Be(PeerRequestRefusal.BadSignature);

        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().BeNull(
            "a refused request used nothing up");
    }

    [Fact]
    public async Task ARequestSignedByAKeyThatIsNotPinnedIsRefusedAndSuspendsNothing()
    {
        await SignedByPersonAsync();
        var pinned = (await _home.FindAsync(_person.Address)).Peer!.Keys.Single();
        var (strangerPrivate, strangerPublic) = PeerJws.GenerateKey();
        var now = _home.Clock.GetUtcNow();
        var claims = new PeerRequestClaims
        {
            Iss = _person.Address, Aud = _home.Address, Iat = now.ToUnixTimeSeconds(), Exp = now.ToUnixTimeSeconds() + 60,
            Jti = "forged", Ver = 1, Method = "POST", Path = Path, BodySha256 = PeerRequestClaims.Hash(Body),
        };

        var underItsOwnName = PeerJws.Sign(strangerPrivate, strangerPublic.Kid, PeerProtocol.RequestTokenType, claims);
        var underThePinnedName = PeerJws.Sign(strangerPrivate, pinned.Kid, PeerProtocol.RequestTokenType, claims);

        (await _home.VerifyAsync(underItsOwnName, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.UnknownKey);
        (await _home.VerifyAsync(underThePinnedName, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.BadSignature);

        (await _home.ListAsync()).Should().ContainSingle()
            .Which.Should().Match<PeerSummary>(p => p.Status == PeerStatus.Active && p.SuspendedAt == null);
        (await _home.FindAsync(_person.Address)).Peer!.Keys.Should().Equal(pinned);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not.a.token")]
    public async Task WhatIsNotASignedRequestIsRefused(string? token)
    {
        await SignedByPersonAsync();

        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.Malformed);
    }

    [Fact]
    public async Task ARequestWhoseClaimsThisServerCannotAcceptIsRefused()
    {
        await SignedByPersonAsync();
        var key = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        var now = _home.Clock.GetUtcNow().ToUnixTimeSeconds();
        var good = new PeerRequestClaims
        {
            Iss = _person.Address, Aud = _home.Address, Iat = now, Exp = now + 60, Jti = "one", Ver = 1,
            Method = "POST", Path = Path, BodySha256 = PeerRequestClaims.Hash(Body),
        };

        Task<PeerRequestVerification> Verify(PeerRequestClaims claims) => _home.VerifyAsync(
            PeerJws.Sign(key.Pkcs8PrivateKey, key.KeyId, PeerProtocol.RequestTokenType, claims), "POST", Path, Body);

        (await Verify(good with { Ver = 2 })).Refusal.Should().Be(PeerRequestRefusal.UnsupportedVersion);
        (await Verify(good with { Exp = now + 3600 })).Refusal.Should().Be(PeerRequestRefusal.LifetimeTooLong);
        (await Verify(good with { Exp = now })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Jti = new string('j', 65) })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Path = "relative" })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Iat = long.MaxValue, Exp = long.MaxValue })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Iss = "https://stranger.example" })).Should().Be(
            new PeerRequestVerification(null, PeerRequestRefusal.PeerRefused, PeerRefusal.Unknown));
        (await Verify(good)).Refusal.Should().BeNull();
    }

    [Fact]
    public async Task UnderOffTheServerServesNoDocumentAndRefusesEveryPeer()
    {
        var token = await SignedByPersonAsync();
        var document = (await _person.DocumentAsync())!;
        var requestsBefore = _network.Requests.Count;

        (await _home.SetPolicyAsync(PeerPolicy.Off)).PeerPolicy.Should().Be(PeerPolicy.Off);

        (await _home.DocumentAsync()).Should().BeNull();
        (await _person.FetchAsync(_home.Address)).Failure.Should().Be(PeerIdentityFetchFailure.NoDocument);
        (await _home.JudgeAsync(_person.Address)).Should().Be(PeerRefusal.PolicyOff);
        (await _home.FindAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.PolicyOff));
        (await _home.PinAsync(_person.Address, document)).Refusal.Should().Be(PeerRefusal.PolicyOff);
        (await _home.ReconcileAsync(_person.Address, document)).Refusal.Should().Be(PeerRefusal.PolicyOff);
        (await _home.VerifyAsync(token, "POST", Path, Body)).Should().Be(
            new PeerRequestVerification(null, PeerRequestRefusal.PeerRefused, PeerRefusal.PolicyOff));

        var requestsWhileOff = _network.Requests.Count;
        (await _home.FetchAsync(_person.Address)).Should().Be(
            new PeerIdentityFetch(null, PeerIdentityFetchFailure.Refused, PeerRefusal.PolicyOff));
        _network.Requests.Should().HaveCount(requestsWhileOff, "a server that is off sends nothing to another");
        requestsWhileOff.Should().Be(requestsBefore + 1, "only the person's server asked, and was told there is no document");

        await _home.SetPolicyAsync(PeerPolicy.Open);

        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().BeNull("the peer was kept while the policy was off");
    }

    [Fact]
    public async Task UnderListedOnlyAServerIsAdmittedOnceTheOperatorListsIt()
    {
        var token = await SignedByPersonAsync();
        var document = (await _person.DocumentAsync())!;
        await _home.SetPolicyAsync(PeerPolicy.ListedOnly);

        (await _home.DocumentAsync()).Should().NotBeNull("listed servers still need the document");
        (await _home.JudgeAsync(_person.Address)).Should().Be(PeerRefusal.NotListed);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.NotListed);
        (await _home.FetchAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.NotListed);
        (await _home.PinAsync(_person.Address, document)).Refusal.Should().Be(PeerRefusal.NotListed);
        (await _home.VerifyAsync(token, "POST", Path, Body)).PeerRefusal.Should().Be(PeerRefusal.NotListed);

        await _home.RuleAsync("https://PERSON.example/", PeerAddressDisposition.Listed);

        (await _home.JudgeAsync(_person.Address)).Should().BeNull();
        (await _home.FetchAsync(_person.Address)).Document.Should().NotBeNull();
        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().BeNull();
    }

    [Theory]
    [InlineData(PeerPolicy.Open)]
    [InlineData(PeerPolicy.ListedOnly)]
    public async Task ABlockedServerIsRefusedUnderEveryPolicyUntilTheBlockIsLifted(PeerPolicy policy)
    {
        var token = await SignedByPersonAsync();
        await _home.SetPolicyAsync(policy);

        var block = (await _home.RuleAsync(_person.Address, PeerAddressDisposition.Blocked))!;

        (await _home.JudgeAsync(_person.Address)).Should().Be(PeerRefusal.Blocked);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.FetchAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.VerifyAsync(token, "POST", Path, Body)).PeerRefusal.Should().Be(PeerRefusal.Blocked);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Blocked);

        var listed = (await _home.RuleAsync(_person.Address, PeerAddressDisposition.Listed))!;

        listed.Id.Should().Be(block.Id, "an address has one rule");
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().BeNull();
    }

    [Fact]
    public async Task ABlockLiftedFromASuspendedPeerLeavesItSuspended()
    {
        await _home.LinkToAsync(_person);
        var (_, unannounced) = PeerJws.GenerateKey();
        var document = (await _person.DocumentAsync())!;
        await _home.ReconcileAsync(_person.Address, document with { Keys = [unannounced] });
        var block = (await _home.RuleAsync(_person.Address, PeerAddressDisposition.Blocked))!;
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Blocked);

        (await _home.InScopeAsync(s => s.GetRequiredService<PeerAddressRules>().RemoveAsync(block.Id, default)))
            .Should().BeTrue();

        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended && p.SuspensionReason == PeerSuspensionReason.KeyChanged);
    }

    [Fact]
    public async Task AServerDoesNotDealWithItselfOrWithWhatIsNotAnAddress()
    {
        var own = (await _home.DocumentAsync())!;

        (await _home.JudgeAsync(_home.Address)).Should().Be(PeerRefusal.Self);
        (await _home.PinAsync("https://HOME.example", own)).Refusal.Should().Be(PeerRefusal.Self);
        (await _home.FindAsync("http://person.example")).Refusal.Should().Be(PeerRefusal.InvalidAddress);
        (await _home.FetchAsync("person.example/site")).Refusal.Should().Be(PeerRefusal.InvalidAddress);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Unknown);
        (await _home.ReconcileAsync(_person.Address, (await _person.DocumentAsync())!)).Refusal.Should().Be(PeerRefusal.Unknown);
        (await _home.RuleAsync("person.example", PeerAddressDisposition.Blocked)).Should().BeNull();
    }

    [Fact]
    public async Task AServerWithNoAddressCannotDealWithAnyServer()
    {
        var token = await SignedByPersonAsync();
        var unaddressed = Server(databases.Home, "");
        var person = (await _home.FindAsync(_person.Address)).Peer!;

        (await unaddressed.DocumentAsync()).Should().BeNull();
        (await unaddressed.JudgeAsync(_person.Address)).Should().Be(PeerRefusal.Unavailable);
        (await unaddressed.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Unavailable);
        (await unaddressed.FetchAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Unavailable);
        (await unaddressed.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.Unavailable);
        var sign = () => unaddressed.SignAsync(person, "POST", Path, Body);
        await sign.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task OnlyADocumentForTheAddressInAVersionBothSpeakIsPinned()
    {
        var document = (await _person.DocumentAsync())!;

        (await _home.PinAsync("https://other.example", document)).Refusal.Should().Be(PeerRefusal.InvalidDocument);
        (await _home.PinAsync(_person.Address, document with { Keys = [] })).Refusal.Should().Be(PeerRefusal.InvalidDocument);
        (await _home.PinAsync(_person.Address, document with { ProtocolVersions = [2, 3] }))
            .Refusal.Should().Be(PeerRefusal.IncompatibleProtocol);
        (await _home.ListAsync()).Should().BeEmpty();

        (await _home.PinAsync(_person.Address, document with { ProtocolVersions = [1, 2] })).Peer!.ProtocolVersion.Should().Be(1);
    }

    [Fact]
    public async Task APeerThatStopsSpeakingAnySharedVersionIsNotDealtWith()
    {
        await _home.LinkToAsync(_person);
        var document = (await _person.DocumentAsync())!;

        var reconciled = await _home.ReconcileAsync(_person.Address, document with { ProtocolVersions = [2] });

        reconciled.Refusal.Should().Be(PeerRefusal.IncompatibleProtocol);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active, "a newer release is not a changed identity");
        (await _home.ReconcileAsync(_person.Address, document)).Peer.Should().NotBeNull();
    }

    [Fact]
    public async Task AnAnnouncedKeyIsPinnedAndTheServerKeepsSigningWithTheOlderOne()
    {
        var token = await SignedByPersonAsync();
        var first = (await _home.FindAsync(_person.Address)).Peer!.Keys.Single();

        var second = await _person.Services.GetRequiredService<PeerSigningKeyStore>()
            .AnnounceNewKeyAsync(_person.Address, default);
        var document = (await _person.DocumentAsync())!;

        document.Keys.Should().Equal(first, second);
        document.KeyAnnouncements.Should().ContainSingle();

        var reconciled = await _home.ReconcileAsync(_person.Address, document);

        reconciled.Peer!.Keys.Should().BeEquivalentTo([first, second]);
        (await PinnedKeysAsync(databases.Home))
            .Should().BeEquivalentTo([(first.Kid, (string?)null, false), (second.Kid, first.Kid, false)]);
        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().BeNull();
        var home = (await _person.FindAsync(_home.Address)).Peer!;
        var next = await _person.SignAsync(home, "POST", Path, Body);
        next.Split('.')[0].Should().Be(token.Split('.')[0], "the older key signs until it is retired");
        (await _home.VerifyAsync(next, "POST", Path, Body)).Refusal.Should().BeNull();
    }

    [Fact]
    public async Task AKeyTheDocumentNoLongerListsIsRetiredAndVerifiesNothing()
    {
        var token = await SignedByPersonAsync();
        var first = (await _home.FindAsync(_person.Address)).Peer!.Keys.Single();
        var second = await _person.Services.GetRequiredService<PeerSigningKeyStore>()
            .AnnounceNewKeyAsync(_person.Address, default);
        await RetireSigningKeyAsync(databases.Person, first.Kid);
        var document = (await _person.DocumentAsync())!;

        document.Keys.Should().Equal(second);
        document.KeyAnnouncements.Should().ContainSingle("the announcement outlives the key that signed it");

        var reconciled = await _home.ReconcileAsync(_person.Address, document);

        reconciled.Peer!.Keys.Should().Equal(second);
        (await _home.VerifyAsync(token, "POST", Path, Body)).Refusal.Should().Be(PeerRequestRefusal.UnknownKey);
        var home = (await _person.FindAsync(_home.Address)).Peer!;
        (await _home.VerifyAsync(await _person.SignAsync(home, "POST", Path, Body), "POST", Path, Body))
            .Refusal.Should().BeNull("the server signs with the announced key now");
    }

    [Fact]
    public async Task AnUnannouncedKeySuspendsThePeerUntilAnOwnerApprovesAgain()
    {
        var token = await SignedByPersonAsync();
        var lost = (await _home.FindAsync(_person.Address)).Peer!.Keys.Single();
        await RetireSigningKeyAsync(databases.Person, lost.Kid);
        var document = (await _person.DocumentAsync())!;
        document.Keys.Should().ContainSingle().Which.Kid.Should().NotBe(lost.Kid);

        var reconciled = await _home.ReconcileAsync(_person.Address, document);

        reconciled.Should().Be(PeerLookup.Refused(PeerRefusal.Suspended));
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended
            && p.SuspensionReason == PeerSuspensionReason.KeyChanged
            && p.SuspendedAt == Start.UtcDateTime
            && p.KeyIds.Single() == lost.Kid);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Suspended);
        (await _home.VerifyAsync(token, "POST", Path, Body)).PeerRefusal.Should().Be(PeerRefusal.Suspended);
        (await _home.ReconcileAsync(_person.Address, document with { Keys = [lost] }))
            .Refusal.Should().Be(PeerRefusal.Suspended, "only an approval ends a suspension");

        var approved = await _home.PinAsync(_person.Address, document);

        approved.Peer!.Keys.Should().Equal(document.Keys);
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Active && p.SuspendedAt == null && p.SuspensionReason == null);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(lost.Kid, (string?)null, true), (document.Keys[0].Kid, (string?)null, false)]);
    }

    [Fact]
    public async Task AnApprovalDoesNotReplaceThePinsOfAPeerInGoodStanding()
    {
        var pinned = (await _home.LinkToAsync(_person)).Keys;
        var document = (await _person.DocumentAsync())!;
        var (_, unannounced) = PeerJws.GenerateKey();

        (await _home.PinAsync(_person.Address, document)).Peer!.Keys.Should().Equal(pinned);

        (await _home.PinAsync(_person.Address, document with { Keys = [unannounced] }))
            .Refusal.Should().Be(PeerRefusal.Suspended, "an approval is held to the rule a refresh is");
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(pinned.Single().Kid, (string?)null, false)]);
    }

    [Fact]
    public async Task ADocumentThatNamesAnotherAddressSuspendsThePeer()
    {
        await _home.LinkToAsync(_person);
        var document = (await _person.DocumentAsync())!;

        (await _home.ReconcileAsync(_person.Address, document with { KeyAnnouncements = null! }))
            .Refusal.Should().Be(PeerRefusal.InvalidDocument);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active, "a broken document is not a changed identity");

        (await _home.ReconcileAsync(_person.Address, document with { Address = "https://moved.example" }))
            .Refusal.Should().Be(PeerRefusal.Suspended);

        (await _home.ListAsync()).Single().SuspensionReason.Should().Be(PeerSuspensionReason.AddressChanged);
    }

    [Fact]
    public async Task TheSigningKeySurvivesAChangeOfInstanceKey()
    {
        var token = await SignedByPersonAsync();
        var before = (await _person.DocumentAsync())!;
        (await _person.Services.GetRequiredService<InstanceKeyCheck>().FindChangeAsync(default))
            .State.Should().Be(InstanceKeyState.Current);
        await _person.DisposeAsync();
        _servers.Remove(_person);

        var restarted = Server(databases.Person, "person.example", instanceKey: "a-new-instance-key-the-old-one-is-gone");

        (await restarted.Services.GetRequiredService<InstanceKeyCheck>().FindChangeAsync(default))
            .State.Should().Be(InstanceKeyState.Changed, "the server did start on another instance key");
        (await restarted.DocumentAsync()).Should().BeEquivalentTo(before);
        (await _home.ReconcileAsync(restarted.Address, (await restarted.DocumentAsync())!)).Peer.Should().NotBeNull();
        var home = (await restarted.FindAsync(_home.Address)).Peer!;
        var afterwards = await restarted.SignAsync(home, "POST", Path, Body);
        afterwards.Split('.')[0].Should().Be(token.Split('.')[0], "the same key signs");
        (await _home.VerifyAsync(afterwards, "POST", Path, Body)).Refusal.Should().BeNull();
        (await SigningKeyCountAsync(databases.Person)).Should().Be(1);
    }

    [Fact]
    public async Task ThePrivateKeyIsStoredAsADataProtectionPayload()
    {
        var key = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);

        await using var db = await _person.Services.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync();
        var stored = await db.PeerSigningKeys.AsNoTracking().SingleAsync();

        stored.ProtectedPrivateKey.Should().NotEqual(key.Pkcs8PrivateKey);
        stored.ProtectedPrivateKey.Take(4).Should().Equal([0x09, 0xF0, 0xC9, 0xF0], "the Data Protection payload header");
        stored.KeyId.Should().Be(key.KeyId);
        PeerJws.PublicKeyOf(key.Pkcs8PrivateKey).Should().Be(key.PublicKey);
    }

    [Fact]
    public async Task ReplicasThatNeedTheFirstKeyAtTheSameMomentMakeOne()
    {
        var replica = Server(databases.Person, "person.example");
        // Each replica's Data Protection key ring is loaded before the race, which is over the signing key.
        await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        await replica.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        await TruncateSigningKeysAsync(databases.Person);

        var keys = await Task.WhenAll(
            _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default),
            replica.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default),
            _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default),
            replica.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default));

        keys.Select(k => k.KeyId).Distinct().Should().ContainSingle();
        keys.Select(k => Convert.ToBase64String(k.Pkcs8PrivateKey)).Distinct().Should().ContainSingle();
        (await SigningKeyCountAsync(databases.Person)).Should().Be(1);
    }

    [Fact]
    public async Task WhatAServerAnswersThatIsNotADocumentIsNotOne()
    {
        _network.Disconnect(_person.Address);
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Unreachable);

        _network.Serve(_person.Address, HttpStatusCode.NotFound, "");
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.NoDocument);

        _network.Serve(_person.Address, HttpStatusCode.Found, "");
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.NoDocument);

        _network.Serve(_person.Address, HttpStatusCode.OK, "<html>");
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Invalid);

        _network.Serve(_person.Address, HttpStatusCode.OK, """{"address":"https://person.example","protocol_versions":[1],"keys":[]}""");
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Invalid);

        _network.Serve(_person.Address, HttpStatusCode.OK, new string(' ', PeerIdentityClient.MaxDocumentBytes + 1));
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Invalid);

        _network.Serve(_person.Address, _ => throw new TaskCanceledException("the client's timeout"));
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Unreachable);
    }

    [Fact]
    public async Task ASitesHostAnswersWithItsServersDocumentWhichIsPinnedOnlyForTheServer()
    {
        var document = (await _person.DocumentAsync())!;
        _network.Serve("https://rhys.person.example", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(document)),
        }));

        var fromTheSite = await _home.FetchAsync("https://rhys.person.example");

        fromTheSite.Document!.Address.Should().Be(_person.Address);
        (await _home.PinAsync("https://rhys.person.example", fromTheSite.Document)).Refusal.Should().Be(PeerRefusal.InvalidDocument);
        (await _home.PinAsync(fromTheSite.Document.Address, fromTheSite.Document)).Peer.Should().NotBeNull();
    }

    [Fact]
    public async Task UsedRequestsArePrunedSomeTimeAfterTheyExpire()
    {
        var nonces = _home.Services.GetRequiredService<PeerRequestNonces>();
        var peer = Guid.CreateVersion7();
        var now = Start.UtcDateTime;

        (await nonces.TryConsumeAsync(peer, "old", now.AddMinutes(1), default)).Should().BeTrue();
        (await nonces.TryConsumeAsync(peer, "old", now.AddMinutes(1), default)).Should().BeFalse();
        (await nonces.TryConsumeAsync(Guid.CreateVersion7(), "old", now.AddMinutes(1), default))
            .Should().BeTrue("an id is one peer's");

        _home.Clock.Advance(TimeSpan.FromMinutes(1) + PeerRequestNonces.PruneMargin - TimeSpan.FromSeconds(1));
        (await nonces.TryConsumeAsync(peer, "old", now.AddMinutes(1), default))
            .Should().BeFalse("the row is kept past the request's expiry");

        _home.Clock.Advance(PeerRequestNonces.PruneInterval + TimeSpan.FromSeconds(2));
        (await nonces.TryConsumeAsync(peer, "new", _home.Clock.GetUtcNow().UtcDateTime.AddMinutes(1), default)).Should().BeTrue();

        await using var db = await _home.Services.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync();
        (await db.PeerRequestNonces.AsNoTracking().Select(n => n.RequestId).ToListAsync()).Should().Equal("new");
    }

    [Fact]
    public async Task TheOperatorListsBlocksAndReadsThroughTheAdminController()
    {
        await _home.LinkToAsync(_person);

        await _home.InScopeAsync(async s =>
        {
            var controller = new PeerAdminController(
                s.GetRequiredService<PeerDirectory>(), s.GetRequiredService<PeerAddressRules>());

            (await controller.SetAddressRule(new UpsertPeerAddressRuleRequest("person.example", PeerAddressDisposition.Blocked), default))
                .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

            var set = await controller.SetAddressRule(
                new UpsertPeerAddressRuleRequest("https://person.example", PeerAddressDisposition.Blocked), default);
            var rule = set.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PeerAddressRule>().Subject;
            rule.Should().Match<PeerAddressRule>(r =>
                r.Address == "https://person.example" && r.Disposition == PeerAddressDisposition.Blocked);

            (await controller.GetAddressRules(default)).Should().BeOfType<OkObjectResult>()
                .Which.Value.Should().BeEquivalentTo(new[] { rule });
            (await controller.GetPeers(default)).Should().BeOfType<OkObjectResult>()
                .Which.Value.Should().BeAssignableTo<IReadOnlyList<PeerSummary>>()
                .Which.Single().Should().Match<PeerSummary>(p =>
                    p.Address == "https://person.example" && p.Status == PeerStatus.Blocked && p.FirstLinkedAt == Start.UtcDateTime);

            (await controller.RemoveAddressRule(rule.Id, default)).Should().BeOfType<NoContentResult>();
            (await controller.RemoveAddressRule(rule.Id, default)).Should().BeOfType<NotFoundResult>();
            (await controller.GetAddressRules(default)).Should().BeOfType<OkObjectResult>()
                .Which.Value.Should().BeAssignableTo<IReadOnlyList<PeerAddressRule>>().Which.Should().BeEmpty();
            return true;
        });
    }

    private static async Task<List<(string KeyId, string? AnnouncedUnder, bool Retired)>> PinnedKeysAsync(TestDatabase database)
    {
        await using var db = TestContexts.Context(database.AppConnectionString);
        var rows = await db.PeerKeys.AsNoTracking().ToListAsync();
        return rows.Select(k => (k.KeyId, k.AnnouncedUnderKeyId, k.RetiredAt != null)).ToList();
    }

    private static async Task<int> SigningKeyCountAsync(TestDatabase database)
    {
        await using var db = TestContexts.Context(database.AppConnectionString);
        return await db.PeerSigningKeys.CountAsync();
    }

    /// <summary>What the operation that retires a key will do; no such operation exists yet.</summary>
    private static async Task RetireSigningKeyAsync(TestDatabase database, string keyId)
    {
        await using var db = TestContexts.Context(database.AppConnectionString);
        (await db.PeerSigningKeys.Where(k => k.KeyId == keyId)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.RetiredAt, (DateTime?)Start.UtcDateTime))).Should().Be(1);
    }

    private static async Task TruncateSigningKeysAsync(TestDatabase database)
    {
        await using var db = TestContexts.Context(database.AppConnectionString);
        await db.PeerSigningKeys.ExecuteDeleteAsync();
    }
}
