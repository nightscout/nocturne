using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Models.Peers;
using Nocturne.API.Services.Peers;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data;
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
    private const string Route = "/api/v4/peer/people";

    private const string Query = "?since=2026-12-01T00%3A00%3A00Z";

    private const string Path = Route + Query;

    private static readonly Guid Site = Guid.Parse("0197a3c4-0000-7000-8000-00000000a001");

    private static readonly Guid Account = Guid.Parse("0197a3c4-0000-7000-8000-00000000b002");

    private const string Json = "application/json";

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
                TRUNCATE remote_accounts, peers, peer_keys, peer_address_rules, peer_key_blocks, peer_request_nonces, peer_signing_keys, platform_policy, instance_key_check;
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
        TestDatabase database,
        string host,
        string instanceKey = PeerTestServer.FirstInstanceKey,
        bool onTheWire = true,
        Dictionary<string, string?>? settings = null)
    {
        var server = new PeerTestServer(
            database, host, onTheWire ? _network : null, new FakeTimeProvider(Start), instanceKey, settings);
        _servers.Add(server);
        return server;
    }

    private static PeerOutboundRequest Outbound(Guid? site = null, Guid? actingAccount = null) =>
        new("POST", Path, Body, Json, site, actingAccount);

    private static PeerInboundRequest Inbound(
        string? token, string method = "POST", string route = Route, byte[]? body = null, string? contentType = Json) =>
        new(token, method, route, Query, body ?? Body, contentType);

    /// <summary>The person's server signs a request to the home server, which both have linked with.</summary>
    private async Task<string> SignedByPersonAsync(Guid? site = null, Guid? actingAccount = null)
    {
        await _home.LinkToAsync(_person);
        var home = await _person.LinkToAsync(_home);
        return await _person.SignAsync(home, Outbound(site, actingAccount));
    }

    /// <summary>The claims of a request the person's server signed, as the JSON they travel in.</summary>
    private static string ClaimsOf(string token) =>
        Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token.Split('.')[1]));

    /// <summary>The same token with other claims under the signature it had.</summary>
    private static string WithClaims(string token, string claims)
    {
        var parts = token.Split('.');
        return $"{parts[0]}.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims))}.{parts[2]}";
    }

    [Fact]
    public async Task ASecondServerReadsTheDocumentPinsTheKeyAndVerifiesASignedRequest()
    {
        var document = (await _home.FetchAsync(_person.Address)).Document!;

        document.Address.Should().Be("https://person.example");
        document.ProtocolVersions.Should().Equal(PeerProtocol.SupportedVersions);
        document.Keys.Should().ContainSingle().Which.Should().Match<PeerJwk>(k => PeerJws.IsValid(k));
        document.KeyAnnouncements.Should().BeEmpty();

        var pinned = await _home.PinAsync(_person.Address);

        pinned.Peer!.Keys.Should().Equal(document.Keys);
        pinned.Peer.ProtocolVersion.Should().Be(1);
        _network.ClientNames.Should().NotBeEmpty().And.OnlyContain(name => name == PeerHttpClient.Name);
        _network.Requests.Should().OnlyContain(uri => uri == new Uri("https://person.example/.well-known/nocturne-peer"));

        var home = await _person.LinkToAsync(_home);
        var token = await _person.SignAsync(home, Outbound());

        var verified = await _home.VerifyAsync(Inbound(token));

        verified.Refusal.Should().BeNull();
        verified.Peer.Should().BeEquivalentTo(pinned.Peer);
        verified.Site.Should().BeNull();
        verified.ActingAccount.Should().BeNull();
    }

    [Fact]
    public async Task ARequestSignedOnAnHttpMessageVerifiesOnTheHttpRequestItArrivesAs()
    {
        await _home.LinkToAsync(_person);
        var home = await _person.LinkToAsync(_home);
        using var message = new HttpRequestMessage(HttpMethod.Post, _home.Address + Path)
        {
            Content = new ByteArrayContent(Body) { Headers = { ContentType = new MediaTypeHeaderValue(Json) } },
        };

        await _person.InScopeAsync(async s =>
        {
            await s.GetRequiredService<PeerRequestSigner>().SignAsync(message, home, Site, Account);
            return true;
        });

        var arrived = Arrived(message.Headers.GetValues(PeerProtocol.RequestHeader).ToArray());
        var verified = await _home.InScopeAsync(s =>
            s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(arrived, default));

        verified.Should().BeEquivalentTo(new { Refusal = (PeerRequestRefusal?)null, Site = (Guid?)Site, ActingAccount = (Guid?)Account });
        verified.Peer!.Address.Should().Be(_person.Address);
        arrived.Body.Position.Should().Be(0, "the endpoint behind the check still reads the body");
    }

    [Theory]
    [InlineData("https://elsewhere.example/api")]
    [InlineData("https://rhys.home.example/api")]
    [InlineData("https://home.example:8443/api")]
    public async Task ARequestIsSignedOnlyForThePeersOwnAddress(string url)
    {
        await _home.LinkToAsync(_person);
        var home = await _person.LinkToAsync(_home);
        using var elsewhere = new HttpRequestMessage(HttpMethod.Get, url);

        var sign = () => _person.InScopeAsync(async s =>
        {
            await s.GetRequiredService<PeerRequestSigner>().SignAsync(elsewhere, home);
            return true;
        });

        await sign.Should().ThrowAsync<ArgumentException>();
        elsewhere.Headers.Contains(PeerProtocol.RequestHeader).Should().BeFalse();
    }

    /// <summary>
    /// Each row is a path as the sender puts it on the wire and as the receiving server holds it
    /// after decoding, which leaves only an encoded slash as it was.
    /// </summary>
    [Theory]
    [InlineData("/peer/people/a%3Ab", "/peer/people/a:b")]
    [InlineData("/peer/people/a:b", "/peer/people/a:b")]
    [InlineData("/peer/people/a%20b", "/peer/people/a b")]
    [InlineData("/peer/people/a+b", "/peer/people/a+b")]
    [InlineData("/peer/people/a%2Bb", "/peer/people/a+b")]
    [InlineData("/peer/people/caf%C3%A9", "/peer/people/caf\u00e9")]
    [InlineData("/peer//people//", "/peer//people//")]
    [InlineData("/peer/people/", "/peer/people/")]
    [InlineData("/peer/people", "/peer/people")]
    public async Task TheSenderAndTheReceiverAgreeOnThePathThatWasSigned(string sent, string received)
    {
        await _home.LinkToAsync(_person);
        var home = await _person.LinkToAsync(_home);
        using var message = new HttpRequestMessage(HttpMethod.Get, _home.Address + sent + "?q=a+b%20c&q=%3A");
        await _person.InScopeAsync(async s =>
        {
            await s.GetRequiredService<PeerRequestSigner>().SignAsync(message, home);
            return true;
        });

        var arrived = new DefaultHttpContext().Request;
        arrived.Method = "GET";
        arrived.Path = new PathString(received);
        arrived.QueryString = new QueryString("?q=a+b%20c&q=%3A");
        arrived.Headers[PeerProtocol.RequestHeader] = message.Headers.GetValues(PeerProtocol.RequestHeader).ToArray();

        (await _home.InScopeAsync(s => s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(arrived, default)))
            .Refusal.Should().BeNull();
    }

    [Theory]
    [InlineData("/peer/people/", "/peer/people")]
    [InlineData("/peer/people", "/peer//people")]
    [InlineData("/peer/people/a%2Fb", "/peer/people/a/b")]
    [InlineData("/peer/people/a%3Ab", "/peer/people/a;b")]
    public async Task APathThatIsNotTheOneSignedIsRefused(string sent, string received)
    {
        await _home.LinkToAsync(_person);
        var home = await _person.LinkToAsync(_home);

        var token = await _person.SignAsync(home, new PeerOutboundRequest("GET", sent));

        (await _home.VerifyAsync(new PeerInboundRequest(token, "GET", received, "?", default)))
            .Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
    }

    /// <summary>
    /// Each row is a path the application holds after the server decoded it once, which still has a
    /// percent sign in it, and the path a token was signed for that it would otherwise pass as.
    /// </summary>
    [Theory]
    [InlineData("/r/%41", "/r/A")]
    [InlineData("/r/a%2Fb", "/r/a%2Fb")]
    [InlineData("/r/a%2fb", "/r/a%2Fb")]
    [InlineData("/r/100%", "/r/100%25")]
    public async Task AReceivedPathThatStillHoldsAPercentSignIsRefusedWhateverWasSigned(string received, string signed)
    {
        await _home.LinkToAsync(_person);
        var home = await _person.LinkToAsync(_home);
        var token = await _person.SignAsync(home, new PeerOutboundRequest("GET", signed));
        var arrived = new DefaultHttpContext().Request;
        arrived.Method = "GET";
        arrived.Path = new PathString(received);
        arrived.Headers[PeerProtocol.RequestHeader] = token;
        var underABase = new DefaultHttpContext().Request;
        underABase.Method = "GET";
        underABase.PathBase = new PathString(received);
        underABase.Path = "/r/A";
        underABase.Headers[PeerProtocol.RequestHeader] = token;

        (await _home.VerifyAsync(new PeerInboundRequest(token, "GET", received, null, default)))
            .Refusal.Should().Be(PeerRequestRefusal.Malformed, "routing binds another value than the one the signed form names");
        (await _home.InScopeAsync(s => s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(arrived, default)))
            .Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await _home.InScopeAsync(s => s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(underABase, default)))
            .Refusal.Should().Be(PeerRequestRefusal.Malformed);
    }

    [Fact]
    public async Task AnHttpRequestWithNoSignatureOrTooLargeABodyIsRefused()
    {
        var token = await SignedByPersonAsync();
        Task<PeerRequestVerification> Verify(HttpRequest request) => _home.InScopeAsync(s =>
            s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(request, default));

        var declaredLarge = Arrived([token]);
        declaredLarge.ContentLength = PeerRequestVerifier.MaxBodyBytes + 1;
        var large = Arrived([token]);
        large.Body = new MemoryStream(new byte[PeerRequestVerifier.MaxBodyBytes + 1]);

        (await Verify(Arrived([]))).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(Arrived([token, token]))).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(declaredLarge)).Refusal.Should().Be(PeerRequestRefusal.BodyTooLarge);
        (await Verify(large)).Refusal.Should().Be(PeerRequestRefusal.BodyTooLarge);
    }

    [Fact]
    public async Task TheBodyOfARequestThatIsNotAPeersIsNeverRead()
    {
        var token = await SignedByPersonAsync();
        var forAnother = WithClaims(token, ClaimsOf(token).Replace("https://home.example", "https://other.example"));
        Task<PeerRequestVerification> Verify(HttpRequest request) => _home.InScopeAsync(s =>
            s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(request, default));

        foreach (var (signature, refusal) in new[]
                 {
                     ("not.a.token", PeerRequestRefusal.Malformed),
                     (forAnother, PeerRequestRefusal.WrongAudience),
                     (WithClaims(token, ClaimsOf(token).Replace("/people", "/secrets")), PeerRequestRefusal.BadSignature),
                 })
        {
            var body = new UnreadStream();
            var request = Arrived([signature]);
            request.Body = body;

            (await Verify(request)).Refusal.Should().Be(refusal);
            body.WasRead.Should().BeFalse();
        }
    }

    private sealed class UnreadStream : MemoryStream
    {
        public bool WasRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WasRead = true;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static HttpRequest Arrived(string[] signatures)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "POST";
        request.Path = "/api/v4/peer/people";
        request.QueryString = new QueryString("?since=2026-12-01T00%3A00%3A00Z");
        request.ContentType = Json;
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

        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().BeNull();

        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().Be(PeerRequestRefusal.Replayed);
        (await anotherProcess.VerifyAsync(Inbound(token))).Refusal.Should().Be(PeerRequestRefusal.Replayed);
    }

    [Fact]
    public async Task TwoProcessesThatGetTheSameRequestAtOnceAcceptItOnce()
    {
        var token = await SignedByPersonAsync();
        var anotherProcess = Server(databases.Home, "home.example");
        await anotherProcess.FindAsync(_person.Address);

        var outcomes = await Task.WhenAll(
            _home.VerifyAsync(Inbound(token)),
            anotherProcess.VerifyAsync(Inbound(token)));

        outcomes.Select(o => o.Refusal).Should().BeEquivalentTo(
            new PeerRequestRefusal?[] { null, PeerRequestRefusal.Replayed });
    }

    [Fact]
    public async Task AnExpiredRequestIsRefused()
    {
        var token = await SignedByPersonAsync();

        _home.Clock.Advance(PeerProtocol.RequestLifetime + PeerProtocol.ClockSkew + TimeSpan.FromSeconds(1));

        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().Be(PeerRequestRefusal.Expired);
    }

    [Fact]
    public async Task ARequestIsAcceptedWhileTheTwoClocksDisagreeByLessThanTheSkew()
    {
        var late = await SignedByPersonAsync();
        _home.Clock.Advance(PeerProtocol.RequestLifetime + PeerProtocol.ClockSkew - TimeSpan.FromSeconds(1));
        (await _home.VerifyAsync(Inbound(late))).Refusal.Should().BeNull();

        _person.Clock.Advance(PeerProtocol.RequestLifetime + 2 * PeerProtocol.ClockSkew - TimeSpan.FromSeconds(2));
        var home = (await _person.FindAsync(_home.Address)).Peer!;
        var early = await _person.SignAsync(home, Outbound());
        (await _home.VerifyAsync(Inbound(early))).Refusal.Should().BeNull();

        _person.Clock.Advance(TimeSpan.FromSeconds(2));
        var tooEarly = await _person.SignAsync(home, Outbound());
        (await _home.VerifyAsync(Inbound(tooEarly))).Refusal.Should().Be(PeerRequestRefusal.NotYetValid);
    }

    [Fact]
    public async Task ARequestAddressedToAnotherServerIsRefused()
    {
        await _home.LinkToAsync(_person);
        var (_, thirdKey) = PeerJws.GenerateKey();
        _network.Serve("https://third.example", new PeerIdentityDocument
        {
            Address = "https://third.example",
            ProtocolVersions = [1],
            Keys = [thirdKey],
        });
        var third = (await _person.PinAsync("https://third.example")).Peer!;

        var token = await _person.SignAsync(third, Outbound());

        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().Be(PeerRequestRefusal.WrongAudience);
    }

    [Fact]
    public async Task ATamperedRequestIsRefused()
    {
        var token = await SignedByPersonAsync();
        var elsewhere = Route.Replace("/people", "/secrets");

        (await _home.VerifyAsync(Inbound(token, body: "{\"people\":[4]}"u8.ToArray())))
            .Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync(Inbound(token, route: elsewhere))).Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync(Inbound(token) with { Query = "?since=2027" })).Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync(Inbound(token) with { Query = null })).Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync(Inbound(token, method: "DELETE"))).Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync(Inbound(token, contentType: "application/x-www-form-urlencoded")))
            .Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync(Inbound(token, contentType: null))).Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await _home.VerifyAsync(Inbound(WithClaims(token, ClaimsOf(token).Replace("/people", "/secrets")), route: elsewhere)))
            .Refusal.Should().Be(PeerRequestRefusal.BadSignature);

        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().BeNull("a refused request used nothing up");
    }

    [Fact]
    public async Task TheSiteAndTheActingAccountAreUnderTheSignature()
    {
        var token = await SignedByPersonAsync(Site, Account);
        var claims = ClaimsOf(token);
        claims.Should().Contain($"\"site\":\"{Site}\"").And.Contain($"\"act\":\"{Account}\"");

        (await _home.VerifyAsync(Inbound(WithClaims(token, claims.Replace(Site.ToString(), Account.ToString())))))
            .Refusal.Should().Be(PeerRequestRefusal.BadSignature);
        (await _home.VerifyAsync(Inbound(WithClaims(token, claims.Replace(Account.ToString(), Site.ToString())))))
            .Refusal.Should().Be(PeerRequestRefusal.BadSignature);
        (await _home.VerifyAsync(Inbound(WithClaims(token, claims.Replace($",\"site\":\"{Site}\"", "")))))
            .Refusal.Should().Be(PeerRequestRefusal.BadSignature);

        (await _home.VerifyAsync(Inbound(token))).Should().BeEquivalentTo(
            new { Refusal = (PeerRequestRefusal?)null, Site = (Guid?)Site, ActingAccount = (Guid?)Account });
    }

    [Fact]
    public async Task ARequestThatArrivesOnASitesHostIsRefused()
    {
        var token = await SignedByPersonAsync(Site);

        var onASitesHost = await _home.InScopeAsync(s =>
        {
            s.GetRequiredService<ITenantAccessor>().SetTenant(
                new TenantContext(Guid.CreateVersion7(), "anna", "Anna", IsActive: true, IsDemo: false));
            return s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(Inbound(token), default);
        });

        onASitesHost.Refusal.Should().Be(PeerRequestRefusal.NotAtApex);
        (await _home.VerifyAsync(Inbound(token))).Site.Should().Be(Site, "the refusal used nothing up");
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
            Iss = _person.Address,
            Aud = _home.Address,
            Iat = now.ToUnixTimeSeconds(),
            Exp = now.ToUnixTimeSeconds() + 60,
            Jti = "forged",
            Ver = 1,
            Method = "POST",
            Path = Path,
            BodySha256 = PeerRequestClaims.Hash(Body),
            ContentType = Json,
        };

        var underItsOwnName = PeerJws.Sign(strangerPrivate, strangerPublic.Kid, PeerProtocol.RequestTokenType, claims);
        var underThePinnedName = PeerJws.Sign(strangerPrivate, pinned.Kid, PeerProtocol.RequestTokenType, claims);

        (await _home.VerifyAsync(Inbound(underItsOwnName))).Refusal.Should().Be(PeerRequestRefusal.UnknownKey);
        (await _home.VerifyAsync(Inbound(underThePinnedName))).Refusal.Should().Be(PeerRequestRefusal.BadSignature);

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

        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().Be(PeerRequestRefusal.Malformed);
    }

    [Fact]
    public async Task ARequestWhoseClaimsThisServerCannotAcceptIsRefused()
    {
        await SignedByPersonAsync();
        var key = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        var now = _home.Clock.GetUtcNow().ToUnixTimeSeconds();
        var good = new PeerRequestClaims
        {
            Iss = _person.Address,
            Aud = _home.Address,
            Iat = now,
            Exp = now + 60,
            Jti = "one",
            Ver = 1,
            Method = "POST",
            Path = Path,
            BodySha256 = PeerRequestClaims.Hash(Body),
            ContentType = Json,
        };

        Task<PeerRequestVerification> Verify(PeerRequestClaims claims) => _home.VerifyAsync(Inbound(
            PeerJws.Sign(key.Pkcs8PrivateKey, key.KeyId, PeerProtocol.RequestTokenType, claims)));

        (await Verify(good with { Ver = 2 })).Refusal.Should().Be(PeerRequestRefusal.UnsupportedVersion);
        (await Verify(good with { Exp = now + 3600 })).Refusal.Should().Be(PeerRequestRefusal.LifetimeTooLong);
        (await Verify(good with { Exp = now })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Jti = new string('j', 65) })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Path = "relative" })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Site = "" })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Site = "rhys" })).Refusal.Should().Be(PeerRequestRefusal.Malformed, "a site is named by its id");
        (await Verify(good with { Site = Site.ToString().ToUpperInvariant() })).Refusal.Should().Be(
            PeerRequestRefusal.Malformed, "an id is written one way");
        (await Verify(good with { Site = Site.ToString("N") })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Act = "" })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Act = "someone@home.example" })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { ContentType = "" })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Iat = long.MaxValue, Exp = long.MaxValue })).Refusal.Should().Be(PeerRequestRefusal.Malformed);
        (await Verify(good with { Iss = "https://stranger.example" })).Refusal.Should().Be(
            PeerRequestRefusal.UnknownKey, "a server that is no peer has no key pinned, and is told no more than that");
        (await Verify(good with { Iss = "not an address" })).Refusal.Should().Be(PeerRequestRefusal.UnknownKey);
        (await Verify(good)).Refusal.Should().BeNull();
    }

    [Fact]
    public async Task ARequestThatCarriesAClaimThisReleaseDoesNotKnowIsRefused()
    {
        var token = await SignedByPersonAsync();
        var key = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        var claims = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(ClaimsOf(token))!;
        claims["only_read"] = JsonSerializer.SerializeToElement(true);
        var extended = PeerJws.Sign(key.Pkcs8PrivateKey, key.KeyId, PeerProtocol.RequestTokenType, claims);

        (await _home.VerifyAsync(Inbound(extended))).Refusal.Should().Be(
            PeerRequestRefusal.UnknownClaim, "a claim that narrows the request must not be dropped unread");
        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().BeNull();
    }

    [Fact]
    public async Task UnderOffTheServerServesNoDocumentAndRefusesEveryPeer()
    {
        var token = await SignedByPersonAsync();

        (await _home.SetPolicyAsync(PeerPolicy.Off)).PeerPolicy.Should().Be(PeerPolicy.Off);

        (await _home.DocumentAsync()).Should().BeNull();
        (await _person.FetchAsync(_home.Address)).Failure.Should().Be(PeerIdentityFetchFailure.NoDocument);
        var sentBefore = _network.Requests.Count;
        (await _home.JudgeAsync(_person.Address)).Should().Be(PeerRefusal.PolicyOff);
        (await _home.FindAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.PolicyOff));
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.PolicyOff);
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.PolicyOff);
        (await _home.VerifyAsync(Inbound(token))).Should().Be(
            new PeerRequestVerification(null, PeerRequestRefusal.PeerRefused, PeerRefusal.PolicyOff));
        (await _home.FetchAsync(_person.Address)).Should().Be(
            new PeerIdentityFetch(null, PeerIdentityFetchFailure.Refused, PeerRefusal.PolicyOff));
        _network.Requests.Should().HaveCount(sentBefore, "a server that is off sends nothing to another");

        await _home.SetPolicyAsync(PeerPolicy.Open);

        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().BeNull("the peer was kept while the policy was off");
    }

    [Fact]
    public async Task UnderListedOnlyAServerIsAdmittedOnceTheOperatorListsIt()
    {
        var token = await SignedByPersonAsync();
        await _home.SetPolicyAsync(PeerPolicy.ListedOnly);
        var sentBefore = _network.Requests.Count;

        (await _home.DocumentAsync()).Should().NotBeNull("listed servers still need the document");
        (await _home.JudgeAsync(_person.Address)).Should().Be(PeerRefusal.NotListed);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.NotListed);
        (await _home.FetchAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.NotListed);
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.NotListed);
        (await _home.VerifyAsync(Inbound(token))).PeerRefusal.Should().Be(PeerRefusal.NotListed);
        _network.Requests.Should().HaveCount(sentBefore, "nothing is sent to a server that is not listed");

        await _home.RuleAsync("https://PERSON.example./", PeerAddressDisposition.Listed);

        (await _home.JudgeAsync(_person.Address)).Should().BeNull();
        (await _home.FetchAsync(_person.Address)).Document.Should().NotBeNull();
        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().BeNull();
    }

    [Theory]
    [InlineData(PeerPolicy.Open)]
    [InlineData(PeerPolicy.ListedOnly)]
    public async Task ABlockedServerIsRefusedUnderEveryPolicyUntilTheBlockIsLifted(PeerPolicy policy)
    {
        var token = await SignedByPersonAsync();
        await _home.SetPolicyAsync(policy);

        var block = (await _home.RuleAsync(_person.Address, PeerAddressDisposition.Blocked))!;
        var sentBefore = _network.Requests.Count;

        (await _home.JudgeAsync(_person.Address)).Should().Be(PeerRefusal.Blocked);
        (await _home.JudgeAsync("https://person.example.")).Should().Be(PeerRefusal.Blocked, "a dot after the host is the same server");
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.FetchAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.VerifyAsync(Inbound(token))).PeerRefusal.Should().Be(PeerRefusal.Blocked);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Blocked);
        _network.Requests.Should().HaveCount(sentBefore, "nothing is sent to a blocked server");

        var listed = (await _home.RuleAsync(_person.Address, PeerAddressDisposition.Listed))!;

        listed.Id.Should().Be(block.Id, "an address has one rule");
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().BeNull();
    }

    [Fact]
    public async Task ABlockedKeyIsRefusedUnderWhateverAddressItShowsUp()
    {
        var token = await SignedByPersonAsync();
        var key = (await _home.FindAsync(_person.Address)).Peer!.Keys.Single();
        var document = (await _person.DocumentAsync())!;
        _network.Serve("https://renamed.example", document with { Address = "https://renamed.example" });
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();

        var block = await blocks.BlockAsync(key.Kid, default);

        (await blocks.BlockAsync(key.Kid, default)).Should().Be(block, "a key is blocked once");
        (await blocks.ListAsync(default)).Should().Equal(block);
        (await _home.JudgeAsync(_person.Address)).Should().BeNull("the address is not what is blocked");
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.VerifyAsync(Inbound(token))).PeerRefusal.Should().Be(PeerRefusal.Blocked);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Blocked);
        (await _home.PinAsync("https://renamed.example")).Refusal.Should().Be(
            PeerRefusal.Blocked, "the same server under another name shows the same key");
        (await _home.ListAsync()).Should().ContainSingle("no peer was made of it");

        (await blocks.RemoveAsync(block.Id, default)).Should().Be(block);
        (await blocks.RemoveAsync(block.Id, default)).Should().BeNull();

        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().BeNull();
        (await _home.PinAsync("https://renamed.example")).Peer.Should().NotBeNull();
    }

    [Fact]
    public async Task ABlockedPeerDoesNotLeaveItsBlockedKeyBehindOnAnApprovalOrARefresh()
    {
        await _home.LinkToAsync(_person);
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var blocked = (await _person.DocumentAsync())!.Keys.Single();
        await _home.InScopeAsync(s => s.GetRequiredService<PeerKeyBlocks>().BlockAsync(blocked.Kid, default));

        await keys.AnnounceNewKeyAsync(_person.Address, default);
        await RetireSigningKeyAsync(databases.Person, blocked.Kid);
        (await _person.DocumentAsync())!.Keys.Should().NotContain(blocked, "the peer now shows only the key the blocked one announced");

        (await _home.PinAsync(_person.Address)).Should().Be(
            PeerLookup.Refused(PeerRefusal.Blocked), "an owner's approval does not undo the operator's block");
        (await _home.ReconcileAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Blocked));

        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(blocked.Kid, (string?)null, false)], "a blocked key announces nothing, so nothing was pinned or retired");
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Blocked);
    }

    [Fact]
    public async Task AKeyReachedOnlyThroughABlockedKeyIsNotPinned()
    {
        await _home.LinkToAsync(_person);
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var first = (await _person.DocumentAsync())!.Keys.Single();
        var between = await keys.AnnounceNewKeyAsync(_person.Address, default);
        await RetireSigningKeyAsync(databases.Person, first.Kid);
        await keys.AnnounceNewKeyAsync(_person.Address, default);
        await RetireSigningKeyAsync(databases.Person, between.Kid);
        await _home.InScopeAsync(s => s.GetRequiredService<PeerKeyBlocks>().BlockAsync(between.Kid, default));

        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(
            PeerRefusal.DocumentBlocked, "the block is on what the document shows, not on the peer as it is held");

        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(first.Kid, (string?)null, false)]);
        (await _home.ListAsync()).Single().SuspendedAt.Should().BeNull("a blocked server is refused, not suspended");
    }

    [Fact]
    public async Task AKeyBlockedAfterThePeerMovedOnFromItBlocksThePeerOnEveryPath()
    {
        var token = await SignedByPersonAsync();
        var peer = (await _home.FindAsync(_person.Address)).Peer!;
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();
        var first = peer.Keys.Single();
        var second = await keys.AnnounceNewKeyAsync(_person.Address, default);
        await _home.ReconcileAsync(_person.Address);
        await RetireSigningKeyAsync(databases.Person, first.Kid);
        var before = await _home.ReconcileAsync(_person.Address);
        before.Peer!.Keys.Should().Equal(second);
        var home = (await _person.FindAsync(_home.Address)).Peer!;
        var signedWithTheSecond = await _person.SignAsync(home, Outbound());
        token.Split('.')[0].Should().NotBe(signedWithTheSecond.Split('.')[0]);

        // Only now is the first key found to have been compromised.
        var block = await blocks.BlockAsync(first.Kid, default);

        (await _home.FindAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Blocked));
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Blocked);
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.VerifyAsync(Inbound(signedWithTheSecond))).Should().Be(
            new PeerRequestVerification(null, PeerRequestRefusal.PeerRefused, PeerRefusal.Blocked));
        (await _home.ReviewAsync(peer.Id)).Review!.BlockedKeyIds.Should().BeEquivalentTo(
            [first.Kid, second.Kid], "the key in use is reached by the block on the key that announced it");

        (await blocks.RemoveAsync(block.Id, default)).Should().Be(block);

        (await _home.FindAsync(_person.Address)).Should().BeEquivalentTo(before);
        (await _home.ReviewAsync(peer.Id)).Review!.BlockedKeyIds.Should().BeEmpty();
        (await _home.VerifyAsync(Inbound(signedWithTheSecond))).Refusal.Should().BeNull();
    }

    [Fact]
    public async Task ABlockOnAKeyTwoChangesBackStillBlocksAndThePeerComesBackOnlyOnAKeyItDidNotAnnounce()
    {
        var peer = await _home.LinkToAsync(_person);
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();
        var first = peer.Keys.Single();
        var second = await keys.AnnounceNewKeyAsync(_person.Address, default);
        await RetireSigningKeyAsync(databases.Person, first.Kid);
        var third = await keys.AnnounceNewKeyAsync(_person.Address, default);
        await RetireSigningKeyAsync(databases.Person, second.Kid);

        (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(third);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(first.Kid, (string?)null, true), (second.Kid, first.Kid, true), (third.Kid, second.Kid, false)],
            "the key on the way is kept, retired, so the lineage is whole");

        var shown = (await SuspendPersonAtHomeAsync()).Keys.Single().Kid;
        var block = await blocks.BlockAsync(first.Kid, default);

        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Blocked);
        (await _home.ReviewAsync(peer.Id)).Review.Should().BeEquivalentTo(new
        {
            PinnedKeyIds = new[] { third.Kid },
            UnannouncedKeyIds = new[] { shown },
            BlockedKeyIds = new[] { first.Kid, second.Kid, third.Kid },
        });

        (await _home.ReinstateAsync(peer.Id, [shown])).Peer!.Keys.Select(k => k.Kid).Should().Equal(
            [shown], "the block is on a key the peer is leaving, not on the one the operator accepts");

        (await blocks.ListAsync(default)).Should().Equal(block);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(shown, (string?)null, false)]);
    }

    [Fact]
    public async Task ABlockMadeWhileTheDocumentIsBeingFetchedIsJudgedBeforeAnythingIsPinned()
    {
        await _home.LinkToAsync(_person);
        var first = (await _person.DocumentAsync())!.Keys.Single();
        var second = await _person.Services.GetRequiredService<PeerSigningKeyStore>().AnnounceNewKeyAsync(_person.Address, default);
        var document = (await _person.DocumentAsync())!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _network.Serve(_person.Address, async (_, _) =>
        {
            asked.TrySetResult();
            await answer.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(document)) };
        });

        var refresh = _home.ReconcileAsync(_person.Address);
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        await _home.InScopeAsync(s => s.GetRequiredService<PeerKeyBlocks>().BlockAsync(second.Kid, default));
        answer.SetResult();

        (await refresh).Should().Be(PeerLookup.Refused(PeerRefusal.DocumentBlocked));
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(first.Kid, (string?)null, false)]);
    }

    [Fact]
    public async Task ABlockCannotLandBetweenARefreshsJudgmentAndItsCommit()
    {
        await _home.LinkToAsync(_person);
        var second = await _person.Services.GetRequiredService<PeerSigningKeyStore>().AnnounceNewKeyAsync(_person.Address, default);
        Task<PeerKeyBlock>? block = null;
        var blockedBeforeTheCommit = true;
        var committing = new BeforeCommit(async () =>
        {
            // The refresh has judged and written, and has not committed.
            block = _home.InScopeAsync(s => s.GetRequiredService<PeerKeyBlocks>().BlockAsync(second.Kid, default));
            await Task.WhenAny(block, Task.Delay(TimeSpan.FromMilliseconds(400)));
            blockedBeforeTheCommit = block.IsCompleted;
        });

        var refreshed = await _home.InScopeAsync(s => new PeerDirectory(
                new SuppliedContextFactory(() => TestContexts.Context(databases.Home.AppConnectionString, interceptors: [committing])),
                s.GetRequiredService<PeerAdmission>(),
                s.GetRequiredService<PeerIdentityClient>(),
                _home.Clock)
            .ReconcileAsync(_person.Address, default));

        blockedBeforeTheCommit.Should().BeFalse("the block waits for the refresh that judged without it");
        refreshed.Peer!.Keys.Should().Contain(second);
        (await block!).KeyId.Should().Be(second.Kid);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked, "and holds from the moment it lands");
    }

    private sealed class BeforeCommit(Func<Task> act) : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        private int _remaining = 1;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Decrement(ref _remaining) == 0)
                await act();
            return result;
        }
    }

    [Fact]
    public async Task AReinstatementDecidedOnAnOlderDocumentIsNotAppliedOverANewerSuspension()
    {
        var peer = await _home.LinkToAsync(_person);
        var earlier = await SuspendPersonAtHomeAsync();
        var shownEarlier = earlier.Keys.Single().Kid;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _network.Serve(_person.Address, async (_, _) =>
        {
            asked.TrySetResult();
            await answer.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(earlier)) };
        });

        var slow = _home.ReinstateAsync(peer.Id, [shownEarlier]);
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        _person.Reconnect();
        (await _home.ReinstateAsync(peer.Id, [shownEarlier])).Peer.Should().NotBeNull("another operator got there first");
        var later = (await SuspendPersonAtHomeAsync()).Keys.Single().Kid;
        answer.SetResult();

        (await slow).Should().Be(PeerLookup.Refused(PeerRefusal.ChangedMeanwhile));
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended && p.KeyIds.Single() == shownEarlier);
        (await _home.ReviewAsync(peer.Id)).Review!.UnannouncedKeyIds.Should().Equal(later);
    }

    [Fact]
    public async Task AServerThatSaysABlockedKeyAnnouncedItsKeyIsNotPinnedAndStaysWithinTheBlockOncePinned()
    {
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();
        var first = (await _person.DocumentAsync())!.Keys.Single();
        var second = await keys.AnnounceNewKeyAsync(_person.Address, default);
        await RetireSigningKeyAsync(databases.Person, first.Kid);
        var third = await keys.AnnounceNewKeyAsync(_person.Address, default);
        await RetireSigningKeyAsync(databases.Person, second.Kid);
        (await _person.DocumentAsync())!.Keys.Should().Equal([third], "this server has never seen the first two");

        var block = await blocks.BlockAsync(first.Kid, default);

        (await _home.PinAsync(_person.Address)).Should().Be(
            PeerLookup.Refused(PeerRefusal.Blocked), "its own document says the blocked key led to the one it shows");
        (await _home.ListAsync()).Should().BeEmpty();

        await blocks.RemoveAsync(block.Id, default);
        (await _home.PinAsync(_person.Address)).Peer!.Keys.Should().Equal(third);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(second.Kid, first.Kid, true), (third.Kid, second.Kid, false)],
            "what the document says of where its key came from is kept with the pin");

        await blocks.BlockAsync(first.Kid, default);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
    }

    [Fact]
    public async Task ASuspendedPeerThatShowsABlockedKeyIsNotReinstated()
    {
        var peer = await _home.LinkToAsync(_person);
        var shown = (await SuspendPersonAtHomeAsync()).Keys.Single().Kid;
        await _home.InScopeAsync(s => s.GetRequiredService<PeerKeyBlocks>().BlockAsync(shown, default));

        (await _home.ReinstateAsync(peer.Id, [shown])).Refusal.Should().Be(PeerRefusal.DocumentBlocked);

        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended && p.KeyIds.Single() == peer.Keys.Single().Kid);
    }

    [Fact]
    public async Task ABlockLiftedFromASuspendedPeerLeavesItSuspended()
    {
        await _home.LinkToAsync(_person);
        await SuspendPersonAtHomeAsync();
        var block = (await _home.RuleAsync(_person.Address, PeerAddressDisposition.Blocked))!;
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Blocked);

        (await _home.InScopeAsync(s => s.GetRequiredService<PeerAddressRules>().RemoveAsync(block.Id, default)))
            .Should().Be(block);

        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended && p.SuspensionReason == PeerSuspensionReason.KeyChanged);
    }

    /// <summary>
    /// The person's server loses its key and starts over with one nothing announced, which the home
    /// server finds when it reads the document again. Returns the document the person's server
    /// serves from then on.
    /// </summary>
    private async Task<PeerIdentityDocument> SuspendPersonAtHomeAsync()
    {
        await TruncateSigningKeysAsync(databases.Person);
        (await _home.ReconcileAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Suspended));
        return (await _person.DocumentAsync())!;
    }

    [Fact]
    public async Task AServerDoesNotDealWithItselfOrWithWhatIsNotAnAddress()
    {
        (await _home.JudgeAsync(_home.Address)).Should().Be(PeerRefusal.Self);
        (await _home.PinAsync("https://HOME.example.")).Refusal.Should().Be(PeerRefusal.Self);
        (await _home.FindAsync("http://person.example")).Refusal.Should().Be(PeerRefusal.InvalidAddress);
        (await _home.FetchAsync("person.example/site")).Refusal.Should().Be(PeerRefusal.InvalidAddress);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Unknown);
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Unknown);
        (await _home.RuleAsync("person.example", PeerAddressDisposition.Blocked)).Should().BeNull();
        _network.Requests.Should().BeEmpty("a server that is not a peer is not asked for its document again");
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
        (await unaddressed.VerifyAsync(Inbound(token))).Refusal.Should().Be(PeerRequestRefusal.Unavailable);
        var sign = () => unaddressed.SignAsync(person, Outbound());
        await sign.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task OnlyAServerThatServesItsOwnDocumentInAVersionBothSpeakBecomesAPeer()
    {
        var document = (await _person.DocumentAsync())!;

        _network.Serve(_person.Address, document with { Address = "https://other.example" });
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.InvalidDocument);
        _network.Serve(_person.Address, document with { Keys = [] });
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.InvalidDocument);
        _network.Serve(_person.Address, document with { ProtocolVersions = [2, 3] });
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.IncompatibleProtocol);
        _network.Disconnect(_person.Address);
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Unreachable);
        _network.Serve(_person.Address, HttpStatusCode.NotFound, "");
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.NoDocument);
        (await _home.ListAsync()).Should().BeEmpty();

        _network.Serve(_person.Address, document with { ProtocolVersions = [1, 2] });
        (await _home.PinAsync(_person.Address)).Peer!.ProtocolVersion.Should().Be(1);
    }

    [Fact]
    public async Task APeerThatStopsSpeakingAnySharedVersionIsNotDealtWith()
    {
        await _home.LinkToAsync(_person);
        var document = (await _person.DocumentAsync())!;
        _network.Serve(_person.Address, document with { ProtocolVersions = [2] });

        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.IncompatibleProtocol);
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.IncompatibleProtocol);

        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active, "a newer release is not a changed identity");
        _person.Reconnect();
        (await _home.ReconcileAsync(_person.Address)).Peer.Should().NotBeNull();
    }

    [Fact]
    public async Task APeerThatDoesNotAnswerWithADocumentIsLeftAsItWas()
    {
        var pinned = await _home.LinkToAsync(_person);

        _network.Disconnect(_person.Address);
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Unreachable);
        _network.Serve(_person.Address, HttpStatusCode.NotFound, "");
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.NoDocument);
        _network.Serve(_person.Address, HttpStatusCode.OK, "<html>");
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.InvalidDocument);

        (await _home.FindAsync(_person.Address)).Peer.Should().BeEquivalentTo(pinned, "a broken answer is not a changed identity");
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

        var reconciled = await _home.ReconcileAsync(_person.Address);

        reconciled.Peer!.Keys.Should().BeEquivalentTo([first, second]);
        (await PinnedKeysAsync(databases.Home))
            .Should().BeEquivalentTo([(first.Kid, (string?)null, false), (second.Kid, first.Kid, false)]);
        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().BeNull();
        var home = (await _person.FindAsync(_home.Address)).Peer!;
        var next = await _person.SignAsync(home, Outbound());
        next.Split('.')[0].Should().Be(token.Split('.')[0], "the older key signs until it is retired");
        (await _home.VerifyAsync(Inbound(next))).Refusal.Should().BeNull();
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

        var reconciled = await _home.ReconcileAsync(_person.Address);

        reconciled.Peer!.Keys.Should().Equal(second);
        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().Be(PeerRequestRefusal.UnknownKey);
        var home = (await _person.FindAsync(_home.Address)).Peer!;
        (await _home.VerifyAsync(Inbound(await _person.SignAsync(home, Outbound()))))
            .Refusal.Should().BeNull("the server signs with the announced key now");
    }

    [Fact]
    public async Task OnlyTheNewestAnnouncementsArePublishedAndAPeerTooFarBehindIsSuspended()
    {
        await _home.LinkToAsync(_person);
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var chain = new List<PeerJwk> { (await _person.DocumentAsync())!.Keys.Single() };
        for (var change = 0; change < PeerKeyAnnouncements.MaxPerDocument + 2; change++)
        {
            chain.Add(await keys.AnnounceNewKeyAsync(_person.Address, default));
            await RetireSigningKeyAsync(databases.Person, chain[^2].Kid);
        }

        var document = (await _person.DocumentAsync())!;

        document.Keys.Should().Equal(chain[^1]);
        document.KeyAnnouncements.Should().HaveCount(PeerKeyAnnouncements.MaxPerDocument);
        PeerKeyAnnouncements.Follow(_person.Address, [chain[2]], document.KeyAnnouncements)
            .Should().ContainKey(chain[^1].Kid, "a server this many key changes behind still finds its way");
        PeerKeyAnnouncements.Follow(_person.Address, [chain[1]], document.KeyAnnouncements).Should().BeEmpty();
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(
            PeerRefusal.Suspended, "the announcement that led from its pin is no longer published");
    }

    [Fact]
    public async Task NoMoreKeysAreAnnouncedThanADocumentMayList()
    {
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        await keys.GetSigningKeyAsync(default);
        for (var key = 1; key < PeerIdentityDocumentCheck.MaxKeys; key++)
            await keys.AnnounceNewKeyAsync(_person.Address, default);

        var oneMore = () => keys.AnnounceNewKeyAsync(_person.Address, default);

        await oneMore.Should().ThrowAsync<InvalidOperationException>();
        PeerIdentityDocumentCheck.IsWellFormed(await _person.DocumentAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task AServerWhoseEveryKeyIsRetiredMakesNoNewOne()
    {
        var home = await _person.LinkToAsync(_home);
        var only = (await _person.DocumentAsync())!.Keys.Single();
        await RetireSigningKeyAsync(databases.Person, only.Kid);

        var sign = () => _person.SignAsync(home, Outbound());

        await sign.Should().ThrowAsync<InvalidOperationException>("a key made now would be one nothing announced");
        (await _person.DocumentAsync()).Should().BeNull();
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.NoDocument);
        (await SigningKeyCountAsync(databases.Person)).Should().Be(1);
    }

    [Fact]
    public async Task AnUnannouncedKeySuspendsThePeerUntilTheOperatorAcceptsTheKeysItShowsNow()
    {
        var token = await SignedByPersonAsync();
        var peer = (await _home.FindAsync(_person.Address)).Peer!;
        var lost = peer.Keys.Single();

        var document = await SuspendPersonAtHomeAsync();

        var shown = document.Keys.Should().ContainSingle().Subject;
        shown.Kid.Should().NotBe(lost.Kid);
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended
            && p.SuspensionReason == PeerSuspensionReason.KeyChanged
            && p.SuspendedAt == Start.UtcDateTime
            && p.KeyIds.Single() == lost.Kid);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Suspended);
        (await _home.VerifyAsync(Inbound(token))).PeerRefusal.Should().Be(PeerRefusal.Suspended);
        var sentBefore = _network.Requests.Count;
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Suspended);
        _network.Requests.Should().HaveCount(sentBefore, "a refresh does not lift a suspension, so it does not ask");

        (await _home.ReviewAsync(peer.Id)).Review.Should().BeEquivalentTo(new PeerIdentityReview(
            peer.Id, _person.Address, _person.Address, [shown.Kid], [lost.Kid], [shown.Kid], [], []));
        (await _home.ReinstateAsync(peer.Id, [lost.Kid])).Refusal.Should().Be(
            PeerRefusal.DocumentChanged, "the operator accepts the keys the peer shows, and it does not show this one");
        (await _home.ReinstateAsync(peer.Id, [shown.Kid, lost.Kid])).Refusal.Should().Be(PeerRefusal.DocumentChanged);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Suspended);

        var reinstated = await _home.ReinstateAsync(peer.Id, [shown.Kid]);

        reinstated.Peer!.Keys.Should().Equal(shown);
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Active && p.SuspendedAt == null && p.SuspensionReason == null);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(shown.Kid, (string?)null, false)], "the keys held are the ones the operator accepted, and no others");
        (await _home.ReinstateAsync(peer.Id, [shown.Kid])).Refusal.Should().Be(PeerRefusal.NotSuspended);
        var home = (await _person.FindAsync(_home.Address)).Peer!;
        (await _home.VerifyAsync(Inbound(await _person.SignAsync(home, Outbound())))).Refusal.Should().BeNull();
    }

    [Fact]
    public async Task AnApprovalOfASuspendedPeerIsRefusedAndChangesNothing()
    {
        await _home.LinkToAsync(_person);
        var before = await PinnedKeysAsync(databases.Home);
        await SuspendPersonAtHomeAsync();
        var suspended = await _home.ListAsync();

        (await _home.PinAsync(_person.Address)).Should().Be(
            PeerLookup.Refused(PeerRefusal.Suspended), "the row is every site's, and one owner does not speak for them");

        (await _home.ListAsync()).Should().BeEquivalentTo(suspended);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task ASuspensionIsLiftedOnlyForADocumentThePeerServesAsItsOwnInAVersionBothSpeak()
    {
        var peer = await _home.LinkToAsync(_person);
        var document = await SuspendPersonAtHomeAsync();
        string[] shown = [document.Keys.Single().Kid];

        (await _home.ReinstateAsync(Guid.CreateVersion7(), shown)).Refusal.Should().Be(PeerRefusal.Unknown);
        (await _home.ReviewAsync(Guid.CreateVersion7())).Refusal.Should().Be(PeerRefusal.Unknown);

        _network.Disconnect(_person.Address);
        (await _home.ReinstateAsync(peer.Id, shown)).Refusal.Should().Be(PeerRefusal.Unreachable);
        (await _home.ReviewAsync(peer.Id)).Refusal.Should().Be(PeerRefusal.Unreachable);

        _network.Serve(_person.Address, document with { Address = "https://moved.example" });
        (await _home.ReinstateAsync(peer.Id, shown)).Refusal.Should().Be(PeerRefusal.InvalidDocument);
        (await _home.ReviewAsync(peer.Id)).Review.Should().BeEquivalentTo(new PeerIdentityReview(
            peer.Id, _person.Address, "https://moved.example", [], [peer.Keys.Single().Kid], [], [], []));

        _network.Serve(_person.Address, document with { ProtocolVersions = [2] });
        (await _home.ReinstateAsync(peer.Id, shown)).Refusal.Should().Be(PeerRefusal.IncompatibleProtocol);

        await _home.RuleAsync(_person.Address, PeerAddressDisposition.Blocked);
        (await _home.ReinstateAsync(peer.Id, shown)).Refusal.Should().Be(PeerRefusal.Blocked);

        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.SuspendedAt != null && p.KeyIds.Single() == peer.Keys.Single().Kid);
    }

    [Fact]
    public async Task AnApprovalOfAPeerInGoodStandingIsARefreshAndPinsNothingAnApprovalAloneWould()
    {
        var pinned = (await _home.LinkToAsync(_person)).Keys;
        var rows = await PinnedKeysAsync(databases.Home);

        (await _home.PinAsync(_person.Address)).Peer!.Keys.Should().Equal(pinned);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(rows);

        var announced = await _person.Services.GetRequiredService<PeerSigningKeyStore>()
            .AnnounceNewKeyAsync(_person.Address, default);
        (await _home.PinAsync(_person.Address)).Peer!.Keys.Should().BeEquivalentTo([pinned.Single(), announced]);

        await TruncateSigningKeysAsync(databases.Person);
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(
            PeerRefusal.Suspended, "what this server read from the peer shows a key nothing announced");
        (await _home.ListAsync()).Single().SuspensionReason.Should().Be(PeerSuspensionReason.KeyChanged);
    }

    [Fact]
    public async Task TwoApprovalsOfANewServerAtTheSameMomentPinItOnce()
    {
        var anotherProcess = Server(databases.Home, "home.example");
        var key = (await _person.DocumentAsync())!.Keys.Single();

        var outcomes = await Task.WhenAll(
            _home.PinAsync(_person.Address),
            anotherProcess.PinAsync(_person.Address),
            _home.PinAsync(_person.Address),
            anotherProcess.PinAsync(_person.Address));

        outcomes.Should().AllSatisfy(o => o.Peer!.Keys.Should().Equal(key));
        outcomes.Select(o => o.Peer!.Id).Distinct().Should().ContainSingle();
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(key.Kid, (string?)null, false)]);
    }

    [Fact]
    public async Task APeerThatListsARetiredKeyAgainIsSuspendedUntilTheOperatorAcceptsItBack()
    {
        var peer = await _home.LinkToAsync(_person);
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var first = (await _person.DocumentAsync())!.Keys.Single();
        var restored = (await _person.DocumentAsync())!;
        var second = await keys.AnnounceNewKeyAsync(_person.Address, default);
        await _home.ReconcileAsync(_person.Address);
        await RetireSigningKeyAsync(databases.Person, first.Kid);
        (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(second);

        // The peer's database is restored from before it changed keys: it lists and signs with the first key again.
        _network.Serve(_person.Address, restored);

        (await _home.ReconcileAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Suspended));
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended && p.SuspensionReason == PeerSuspensionReason.RetiredKeyReturned);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(first.Kid, (string?)null, true), (second.Kid, first.Kid, false)], "nothing comes back into use by itself");
        (await _home.ReviewAsync(peer.Id)).Review.Should().BeEquivalentTo(new PeerIdentityReview(
            peer.Id, _person.Address, _person.Address, [first.Kid], [second.Kid], [], [first.Kid], []));

        (await _home.ReinstateAsync(peer.Id, [first.Kid])).Peer!.Keys.Should().Equal(first);

        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(first.Kid, (string?)null, false)], "the operator brought the key back, and the key it is leaving is gone");
    }

    [Fact]
    public async Task AKeyTheOperatorAcceptsKeepsTheLineageItsAnnouncementShows()
    {
        var peer = await _home.LinkToAsync(_person);
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var first = (await _person.DocumentAsync())!.Keys.Single();
        var second = await keys.AnnounceNewKeyAsync(_person.Address, default);
        await _home.ReconcileAsync(_person.Address);
        await RetireSigningKeyAsync(databases.Person, first.Kid);
        await _home.ReconcileAsync(_person.Address);

        // The peer goes back to its first key and announces a third under it.
        await using (var db = TestContexts.Context(databases.Person.AppConnectionString))
        {
            await db.PeerSigningKeys.Where(k => k.KeyId == first.Kid)
                .ExecuteUpdateAsync(u => u.SetProperty(k => k.RetiredAt, (DateTime?)null));
        }

        await RetireSigningKeyAsync(databases.Person, second.Kid);
        var third = await keys.AnnounceNewKeyAsync(_person.Address, default);

        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Suspended);
        (await _home.ListAsync()).Single().SuspensionReason.Should().Be(
            PeerSuspensionReason.KeyChanged, "a retired key announces nothing, so the third key is one nothing in use announced");
        (await _home.ReviewAsync(peer.Id)).Review.Should().BeEquivalentTo(new
        {
            UnannouncedKeyIds = new[] { third.Kid },
            RetiredKeyIds = new[] { first.Kid },
        });

        (await _home.ReinstateAsync(peer.Id, [first.Kid, third.Kid])).Peer!.Keys.Should().BeEquivalentTo([first, third]);

        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(first.Kid, (string?)null, false), (second.Kid, first.Kid, true), (third.Kid, first.Kid, false)],
            "an accepted key announced the second, and the document does not list it: the peer withdrew it");
    }

    [Fact]
    public async Task AnApprovalThatFindsARetiredKeyListedAgainSuspendsToo()
    {
        await _home.LinkToAsync(_person);
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var first = (await _person.DocumentAsync())!.Keys.Single();
        var both = await keys.AnnounceNewKeyAsync(_person.Address, default);
        var withBoth = (await _person.DocumentAsync())!;
        await _home.ReconcileAsync(_person.Address);
        await RetireSigningKeyAsync(databases.Person, first.Kid);
        await _home.ReconcileAsync(_person.Address);
        _network.Serve(_person.Address, withBoth);

        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Suspended);

        (await _home.ListAsync()).Single().SuspensionReason.Should().Be(PeerSuspensionReason.RetiredKeyReturned);
        (await PinnedKeysAsync(databases.Home)).Should().Contain((both.Kid, first.Kid, false));
    }

    [Fact]
    public async Task ARefreshOvertakenByANewerOneIsNotApplied()
    {
        await _home.LinkToAsync(_person);
        var anotherProcess = Server(databases.Home, "home.example");
        var first = (await _person.DocumentAsync())!.Keys.Single();
        var overtaken = (await _person.DocumentAsync())!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _network.Serve(_person.Address, async (_, _) =>
        {
            asked.TrySetResult();
            await answer.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(overtaken)) };
        });

        var slow = _home.ReconcileAsync(_person.Address);
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        var second = await _person.Services.GetRequiredService<PeerSigningKeyStore>().AnnounceNewKeyAsync(_person.Address, default);
        _person.Reconnect();
        (await anotherProcess.ReconcileAsync(_person.Address)).Peer!.Keys.Should().BeEquivalentTo([first, second]);
        answer.SetResult();

        (await slow).Should().Be(
            PeerLookup.Refused(PeerRefusal.ChangedMeanwhile), "the answer it waited for is older than what the row already holds");
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(first.Kid, (string?)null, false), (second.Kid, first.Kid, false)],
            "applied, the older document would have retired the key it does not list");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACommitThatLandsButReportsFailureIsReportedAsWhatItDid(bool reinstating)
    {
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, beforeFault: async () =>
        {
            // Another writer changes the row between the commit and the check of it.
            await using var other = TestContexts.Context(databases.Home.AppConnectionString);
            await other.Peers.ExecuteUpdateAsync(s => s.SetProperty(p => p.SysUpdatedAt, Start.UtcDateTime.AddHours(1)));
        });
        Guid? suspended = null;
        if (reinstating)
        {
            suspended = (await _home.LinkToAsync(_person)).Id;
            await SuspendPersonAtHomeAsync();
        }

        var shown = (await _person.DocumentAsync())!.Keys.Single();

        var outcome = await _home.InScopeAsync(s =>
        {
            var directory = new PeerDirectory(
                new SuppliedContextFactory(() => TestContexts.Context(
                    databases.Home.AppConnectionString,
                    interceptors: [fault],
                    npgsql: o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))),
                s.GetRequiredService<PeerAdmission>(),
                s.GetRequiredService<PeerIdentityClient>(),
                _home.Clock);
            return suspended is { } id
                ? directory.ReinstateAsync(id, [shown.Kid], default)
                : directory.PinAsync(_person.Address, default);
        });

        fault.Fired.Should().BeTrue();
        outcome.Peer!.Keys.Should().Equal([shown], "the write landed, so the answer is the peer and not a refusal");
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
        (await PinnedKeysAsync(databases.Home)).Where(k => !k.Retired).Should().ContainSingle();
    }

    [Fact]
    public async Task ADocumentThatNamesAnotherAddressSuspendsThePeer()
    {
        await _home.LinkToAsync(_person);
        var document = (await _person.DocumentAsync())!;
        _network.Serve(_person.Address, document with { Address = "https://moved.example" });

        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Suspended);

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
        (await _home.ReconcileAsync(restarted.Address)).Peer.Should().NotBeNull();
        var home = (await restarted.FindAsync(_home.Address)).Peer!;
        var afterwards = await restarted.SignAsync(home, Outbound());
        afterwards.Split('.')[0].Should().Be(token.Split('.')[0], "the same key signs");
        (await _home.VerifyAsync(Inbound(afterwards))).Refusal.Should().BeNull();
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
        PeerSigningKeyStore[] stores =
        [
            _person.Services.GetRequiredService<PeerSigningKeyStore>(),
            replica.Services.GetRequiredService<PeerSigningKeyStore>(),
        ];
        // Each replica's Data Protection key ring is loaded before the races, which are over the signing key.
        foreach (var store in stores)
            await store.GetSigningKeyAsync(default);

        for (var round = 0; round < 30; round++)
        {
            await TruncateSigningKeysAsync(databases.Person);

            var keys = await Task.WhenAll(
                stores[0].GetSigningKeyAsync(default),
                stores[1].GetSigningKeyAsync(default),
                stores[0].GetPublishedAsync(default).ContinueWith(_ => stores[0].GetSigningKeyAsync(default)).Unwrap(),
                stores[1].GetSigningKeyAsync(default));

            keys.Select(k => k.KeyId).Distinct().Should().ContainSingle();
            keys.Select(k => Convert.ToBase64String(k.Pkcs8PrivateKey)).Distinct().Should().ContainSingle();
            (await SigningKeyCountAsync(databases.Person)).Should().Be(1);
        }
    }

    [Fact]
    public async Task AnnouncementsAtTheSameMomentNeverPassTheNumberOfKeysADocumentMayList()
    {
        var replica = Server(databases.Person, "person.example");
        PeerSigningKeyStore[] stores =
        [
            _person.Services.GetRequiredService<PeerSigningKeyStore>(),
            replica.Services.GetRequiredService<PeerSigningKeyStore>(),
        ];
        foreach (var store in stores)
            await store.GetSigningKeyAsync(default);
        for (var key = 1; key < PeerIdentityDocumentCheck.MaxKeys - 2; key++)
            await stores[0].AnnounceNewKeyAsync(_person.Address, default);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(async attempt =>
        {
            try
            {
                return await stores[attempt % 2].AnnounceNewKeyAsync(_person.Address, default);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }));

        var document = (await _person.DocumentAsync())!;
        document.Keys.Count.Should().BeLessThanOrEqualTo(
            PeerIdentityDocumentCheck.MaxKeys, "two places were left, and twelve tried for them");
        PeerIdentityDocumentCheck.IsWellFormed(document).Should().BeTrue();
        attempts.OfType<PeerJwk>().Should().OnlyContain(key => document.Keys.Contains(key));
    }

    [Fact]
    public async Task WhatAServerAnswersThatIsNotItsDocumentIsNotOne()
    {
        var document = JsonSerializer.Serialize((await _person.DocumentAsync())!);

        _network.Disconnect(_person.Address);
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Unreachable);

        _network.Serve(_person.Address, HttpStatusCode.NotFound, "");
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.NoDocument);

        _network.Serve(_person.Address, HttpStatusCode.OK, "<html>");
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Invalid);

        _network.Serve(_person.Address, HttpStatusCode.OK, """{"address":"https://person.example","protocol_versions":[1],"keys":[]}""");
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Invalid);

        _network.Serve(_person.Address, HttpStatusCode.OK, document.Insert(1, "\"address\":\"https://other.example\","));
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(
            PeerIdentityFetchFailure.Invalid, "a member named twice reads differently to different readers");

        _network.Serve(_person.Address, HttpStatusCode.OK, new string(' ', PeerIdentityClient.MaxDocumentBytes + 1));
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Invalid);

        _network.Serve(_person.Address, (_, _) => throw new TaskCanceledException("the client's timeout"));
        (await _home.FetchAsync(_person.Address)).Failure.Should().Be(PeerIdentityFetchFailure.Unreachable);

        _network.Serve(_person.Address, HttpStatusCode.OK, document.Replace("\"keys\"", "\"later_member\":7,\"keys\""));
        (await _home.FetchAsync(_person.Address)).Document.Should().NotBeNull("a later release may say more about itself");
    }

    [Fact]
    public async Task ASitesHostIsNotAServersAddress()
    {
        var document = (await _person.DocumentAsync())!;
        _network.Serve("https://rhys.person.example", document);

        (await _home.FetchAsync("https://rhys.person.example")).Should().Be(new PeerIdentityFetch(
            null, PeerIdentityFetchFailure.NamesAnotherAddress, StatedAddress: _person.Address));
        (await _home.PinAsync("https://rhys.person.example")).Refusal.Should().Be(PeerRefusal.InvalidDocument);
        (await _home.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task APeerThatSendsHeadersAndThenTricklesTheBodyIsGivenUpOn()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _network.Serve(_person.Address, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NeverEndingStream(reading)),
        }));

        var fetch = _home.FetchAsync(_person.Address);
        await reading.Task.WaitAsync(Eventually.DefaultPatience);
        fetch.IsCompleted.Should().BeFalse();
        _home.Clock.Advance(PeerHttpClient.Timeout);

        (await fetch).Failure.Should().Be(PeerIdentityFetchFailure.Unreachable);
    }

    /// <summary>A body that has begun and never arrives.</summary>
    private sealed class NeverEndingStream(TaskCompletionSource reading) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    /// <summary>
    /// Through the client the API registers, not the test wire: a peer on a private address is not
    /// connected to unless the operator allowed it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRegisteredClientReachesOnlyWhatTheOperatorAllows(bool allowPrivateAddresses)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var server = Server(
            databases.Home,
            "home.example",
            onTheWire: false,
            settings: new() { ["Peers:AllowPrivateAddresses"] = allowPrivateAddresses.ToString() });

        var fetch = server.FetchAsync(address);
        if (allowPrivateAddresses)
        {
            // Hangs up on the TLS handshake, which is as far as this needs the connection to get.
            using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(Eventually.DefaultPatience);
        }

        (await fetch).Failure.Should().Be(PeerIdentityFetchFailure.Unreachable);
        listener.Pending().Should().BeFalse();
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

        var audit = new Mock<IAuthAuditService>();
        void Logged(string eventType, params string[] details) => audit.Verify(a => a.LogInstanceWideAsync(
            eventType, true, It.IsAny<string?>(), It.IsAny<string?>(), null,
            It.Is<string>(json => details.All(detail => json.Contains(detail)) && json.Contains("\"kind\":\"global\"")),
            It.Is<AuthAuditActor>(actor => actor != null)), Times.Once);

        await _home.InScopeAsync(async s =>
        {
            var controller = Controller(s, audit.Object);

            (await controller.SetAddressRule(new UpsertPeerAddressRuleRequest("person.example", PeerAddressDisposition.Blocked), default))
                .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
            audit.Invocations.Should().BeEmpty("nothing was changed");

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

            Logged(AuthAuditEventType.PeerAddressRuleSet, "\"address\":\"https://person.example\"", "\"disposition\":\"blocked\"");

            (await controller.RemoveAddressRule(rule.Id, default)).Should().BeOfType<NoContentResult>();
            (await controller.RemoveAddressRule(rule.Id, default)).Should().BeOfType<NotFoundResult>();
            Logged(AuthAuditEventType.PeerAddressRuleRemoved, "\"address\":\"https://person.example\"");

            var keyId = (await _home.ListAsync()).Single().KeyIds.Single();
            var block = (await controller.BlockKey(new UpsertPeerKeyBlockRequest(keyId), default))
                .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PeerKeyBlock>().Subject;
            block.KeyId.Should().Be(keyId);
            (await controller.GetKeyBlocks(default)).Should().BeOfType<OkObjectResult>()
                .Which.Value.Should().BeEquivalentTo(new[] { block });
            (await controller.GetPeers(default)).Should().BeOfType<OkObjectResult>()
                .Which.Value.Should().BeAssignableTo<IReadOnlyList<PeerSummary>>()
                .Which.Single().Status.Should().Be(PeerStatus.Blocked);
            Logged(AuthAuditEventType.PeerKeyBlocked, $"\"key_id\":\"{keyId}\"");
            (await controller.UnblockKey(block.Id, default)).Should().BeOfType<NoContentResult>();
            (await controller.UnblockKey(block.Id, default)).Should().BeOfType<NotFoundResult>();
            Logged(AuthAuditEventType.PeerKeyUnblocked, $"\"key_id\":\"{keyId}\"");
            audit.Invocations.Should().HaveCount(4, "a read, and a change that found nothing, leave no row");
            (await controller.GetAddressRules(default)).Should().BeOfType<OkObjectResult>()
                .Which.Value.Should().BeAssignableTo<IReadOnlyList<PeerAddressRule>>().Which.Should().BeEmpty();
            return true;
        });
    }

    [Fact]
    public async Task TheOperatorSeesWhatASuspendedPeerShowsAndLiftsTheSuspensionThroughTheAdminController()
    {
        var peer = await _home.LinkToAsync(_person);
        var shown = (await SuspendPersonAtHomeAsync()).Keys.Single().Kid;
        var audit = new Mock<IAuthAuditService>();

        await _home.InScopeAsync(async s =>
        {
            var controller = Controller(s, audit.Object);

            (await controller.ReviewIdentity(Guid.CreateVersion7(), default)).Should().BeOfType<NotFoundResult>();
            (await controller.Reinstate(Guid.CreateVersion7(), new ReinstatePeerRequest([shown]), default))
                .Should().BeOfType<NotFoundResult>();
            audit.Invocations.Should().BeEmpty("nothing was tried on a peer that does not exist");

            (await controller.ReviewIdentity(peer.Id, default)).Should().BeOfType<OkObjectResult>()
                .Which.Value.Should().BeOfType<PeerIdentityReview>()
                .Which.UnannouncedKeyIds.Should().Equal(shown);

            var refused = await controller.Reinstate(peer.Id, new ReinstatePeerRequest([peer.Keys.Single().Kid]), default);
            Conflict(refused).Should().Be("document_changed");
            Audited(audit, success: false, error: "document_changed", peer.Id, peer.Keys.Single().Kid);

            (await controller.Reinstate(peer.Id, new ReinstatePeerRequest([shown]), default)).Should().BeOfType<NoContentResult>();
            Audited(audit, success: true, error: null, peer.Id, shown);

            _network.Disconnect(_person.Address);
            Conflict(await controller.ReviewIdentity(peer.Id, default)).Should().Be("unreachable");
            return true;
        });

        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Active && p.KeyIds.Single() == shown);
    }

    private static PeerAdminController Controller(IServiceProvider services, IAuthAuditService audit) =>
        new(
            services.GetRequiredService<PeerDirectory>(),
            services.GetRequiredService<PeerAddressRules>(),
            services.GetRequiredService<PeerKeyBlocks>(),
            audit)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static object? Conflict(IActionResult result)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        return problem.Value.Should().BeOfType<ProblemDetails>().Subject.Extensions["reason"];
    }

    private static void Audited(Mock<IAuthAuditService> audit, bool success, string? error, Guid peerId, string keyId) =>
        audit.Verify(a => a.LogInstanceWideAsync(
            AuthAuditEventType.PeerReinstated,
            success,
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            error,
            It.Is<string>(details => details.Contains(peerId.ToString()) && details.Contains(keyId) && details.Contains("\"kind\":\"global\"")),
            It.Is<AuthAuditActor>(actor => actor != null)), Times.Once);

    [Fact]
    public async Task TheOperatorSuspendsAndRefreshesAPeerThroughTheAdminController()
    {
        var peer = await _home.LinkToAsync(_person);
        var audit = new Mock<IAuthAuditService>();
        void Logged(string eventType, string? error) => audit.Verify(a => a.LogInstanceWideAsync(
            eventType,
            error == null,
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            error,
            It.Is<string>(details => details.Contains(peer.Id.ToString()) && details.Contains("\"kind\":\"global\"")),
            It.Is<AuthAuditActor>(actor => actor != null)), Times.Once);

        await _home.InScopeAsync(async s =>
        {
            var controller = Controller(s, audit.Object);

            (await controller.Suspend(Guid.CreateVersion7(), default)).Should().BeOfType<NotFoundResult>();
            (await controller.Refresh(Guid.CreateVersion7(), default)).Should().BeOfType<NotFoundResult>();
            audit.Invocations.Should().BeEmpty("nothing was tried on a peer that does not exist");

            (await controller.Refresh(peer.Id, default)).Should().BeOfType<NoContentResult>();
            Logged(AuthAuditEventType.PeerRefreshed, null);
            (await controller.Suspend(peer.Id, default)).Should().BeOfType<NoContentResult>();
            Logged(AuthAuditEventType.PeerSuspended, null);

            Conflict(await controller.Refresh(peer.Id, default)).Should().Be("suspended");
            Logged(AuthAuditEventType.PeerRefreshed, "suspended");
            return true;
        });

        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended && p.SuspensionReason == PeerSuspensionReason.ByOperator);
    }

    [Fact]
    public async Task TheOperatorSuspendsAPeerWhateverItsDocumentShowsAndOnlyAReinstatementBringsItBack()
    {
        var token = await SignedByPersonAsync();
        var peer = (await _home.FindAsync(_person.Address)).Peer!;
        var rows = await PinnedKeysAsync(databases.Home);

        (await _home.SuspendAsync(Guid.CreateVersion7())).Should().BeFalse();
        (await _home.RefreshAsync(Guid.CreateVersion7())).Refusal.Should().Be(PeerRefusal.Unknown);
        (await _home.RefreshAsync(peer.Id)).Peer.Should().BeEquivalentTo(peer);

        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();

        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended
            && p.SuspensionReason == PeerSuspensionReason.ByOperator
            && p.SuspendedAt == Start.UtcDateTime);
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue("an operator's suspension always takes effect");
        (await _home.VerifyAsync(Inbound(token))).PeerRefusal.Should().Be(PeerRefusal.Suspended);
        var sentBefore = _network.Requests.Count;
        (await _home.RefreshAsync(peer.Id)).Refusal.Should().Be(PeerRefusal.Suspended);
        _network.Requests.Should().HaveCount(sentBefore, "a suspended peer is not asked");
        (await _home.PinAsync(_person.Address)).Refusal.Should().Be(
            PeerRefusal.Suspended, "an owner's approval does not undo the operator");

        (await _home.ReinstateAsync(peer.Id, [peer.Keys.Single().Kid])).Peer.Should().BeEquivalentTo(peer);

        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(rows);
        (await _home.VerifyAsync(Inbound(token))).Refusal.Should().BeNull();
    }

    [Fact]
    public async Task ARefreshDecidedBeforeTheOperatorSuspendedThePeerIsNotAppliedOverTheSuspension()
    {
        var peer = await _home.LinkToAsync(_person);
        await _person.Services.GetRequiredService<PeerSigningKeyStore>().AnnounceNewKeyAsync(_person.Address, default);
        var document = (await _person.DocumentAsync())!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _network.Serve(_person.Address, async (_, _) =>
        {
            asked.TrySetResult();
            await answer.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(document)) };
        });

        var refresh = _home.ReconcileAsync(_person.Address);
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
        answer.SetResult();

        (await refresh).Should().Be(PeerLookup.Refused(PeerRefusal.ChangedMeanwhile));
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(peer.Keys.Single().Kid, (string?)null, false)], "the announced key was read for a row the operator has since changed");
        (await _home.ListAsync()).Single().SuspensionReason.Should().Be(PeerSuspensionReason.ByOperator);
    }

    [Fact]
    public async Task APeerWhoseKeyWasStolenComesBackOnAFreshKeyWhileTheStolenKeyStaysBlocked()
    {
        await _person.LinkToAsync(_home);
        var peer = await _home.LinkToAsync(_person);
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();
        var stolen = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        var (thiefsPrivate, thiefs) = PeerJws.GenerateKey();

        // Whoever stole the key holds the peer's address for a while and announces a key of their own under it.
        var takenOver = new PeerIdentityDocument
        {
            Address = _person.Address,
            ProtocolVersions = [1],
            Keys = [thiefs],
            KeyAnnouncements = [PeerKeyAnnouncements.Sign(stolen.Pkcs8PrivateKey, stolen.KeyId, _person.Address, thiefs, Start)],
        };
        _network.Serve(_person.Address, takenOver);
        (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(thiefs);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(stolen.KeyId, (string?)null, true), (thiefs.Kid, stolen.KeyId, false)]);
        var thiefsRequest = RequestSignedWith(thiefsPrivate, thiefs.Kid);

        // The peer has its address back and starts over with a key nothing announced.
        await TruncateSigningKeysAsync(databases.Person);
        _person.Reconnect();
        var fresh = (await _person.DocumentAsync())!.Keys.Single();

        var block = await blocks.BlockAsync(stolen.KeyId, default);

        (await _home.FindAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Blocked), "the block refuses the peer at once");
        (await _home.VerifyAsync(Inbound(thiefsRequest))).PeerRefusal.Should().Be(PeerRefusal.Blocked);
        var sentBefore = _network.Requests.Count;
        (await _home.RefreshAsync(peer.Id)).Refusal.Should().Be(PeerRefusal.Blocked);
        _network.Requests.Should().HaveCount(sentBefore, "a blocked peer is not asked, so no refresh suspends it");
        (await _home.ReinstateAsync(peer.Id, [fresh.Kid])).Refusal.Should().Be(
            PeerRefusal.NotSuspended, "the fresh key is not blocked, and there is no suspension to lift yet");

        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();

        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Blocked && p.SuspensionReason == PeerSuspensionReason.ByOperator && p.SuspendedAt == Start.UtcDateTime);
        (await _home.ReviewAsync(peer.Id)).Review.Should().BeEquivalentTo(new PeerIdentityReview(
            peer.Id, _person.Address, _person.Address, [fresh.Kid], [thiefs.Kid], [fresh.Kid], [], [thiefs.Kid, stolen.KeyId]));

        (await _home.ReinstateAsync(peer.Id, [fresh.Kid])).Peer!.Keys.Should().Equal(fresh);

        (await blocks.ListAsync(default)).Should().Equal([block], "the block was never lifted");
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(fresh.Kid, (string?)null, false)], "the stolen key and the key it announced are gone from the peer");
        (await _home.VerifyAsync(Inbound(thiefsRequest))).Refusal.Should().Be(PeerRequestRefusal.UnknownKey);
        var home = (await _person.FindAsync(_home.Address)).Peer!;
        (await _home.VerifyAsync(Inbound(await _person.SignAsync(home, Outbound())))).Refusal.Should().BeNull();

        // The peer's own document goes on carrying the announcement the stolen key signed.
        _network.Serve(_person.Address, (await _person.DocumentAsync())! with { KeyAnnouncements = takenOver.KeyAnnouncements });
        (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(fresh);
        (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(fresh);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(fresh.Kid, (string?)null, false)], "no key in use signed that announcement, so nothing of it is held");
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);

        // Whoever stole the key takes the address again.
        _network.Serve(_person.Address, takenOver);
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(
            PeerRefusal.DocumentBlocked, "the document says the blocked key announced the key it lists");
        (await _home.FindAsync(_person.Address)).Peer!.Keys.Should().Equal([fresh], "and nothing of a refused document is taken");

        _network.Serve(_person.Address, takenOver with { KeyAnnouncements = [] });
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Suspended);
        (await _home.ListAsync()).Single().SuspensionReason.Should().Be(
            PeerSuspensionReason.KeyChanged, "the key was removed with the reinstatement, so this server holds no row for it");
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(fresh.Kid, (string?)null, false)]);
    }

    [Fact]
    public async Task APeerIsNotReinstatedToAKeyItsDocumentSaysABlockedKeyAnnounced()
    {
        var peer = await _home.LinkToAsync(_person);
        var blocked = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        var (strangersPrivate, _) = PeerJws.GenerateKey();
        var (_, next) = PeerJws.GenerateKey();
        await _home.InScopeAsync(s => s.GetRequiredService<PeerKeyBlocks>().BlockAsync(blocked.KeyId, default));
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
        var descends = new PeerIdentityDocument
        {
            Address = _person.Address,
            ProtocolVersions = [1],
            Keys = [next],
            KeyAnnouncements = [PeerKeyAnnouncements.Sign(blocked.Pkcs8PrivateKey, blocked.KeyId, _person.Address, next, Start)],
        };

        _network.Serve(_person.Address, descends);
        (await _home.ReinstateAsync(peer.Id, [next.Kid])).Refusal.Should().Be(
            PeerRefusal.DocumentBlocked, "whoever holds the blocked key could have announced this one");
        (await _home.ReviewAsync(peer.Id)).Review!.BlockedKeyIds.Should().BeEquivalentTo([blocked.KeyId, next.Kid]);

        _network.Serve(_person.Address, descends with
        {
            KeyAnnouncements = [PeerKeyAnnouncements.Sign(strangersPrivate, blocked.KeyId, _person.Address, next, Start)],
        });
        (await _home.ReinstateAsync(peer.Id, [next.Kid])).Refusal.Should().Be(
            PeerRefusal.DocumentBlocked, "what the document says announced its key counts, whoever signed the announcement");
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(blocked.KeyId, (string?)null, false)]);

        _network.Serve(_person.Address, descends with { KeyAnnouncements = [] });
        (await _home.ReinstateAsync(peer.Id, [next.Kid])).Peer!.Keys.Should().Equal(next);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(next.Kid, (string?)null, false)]);
    }

    [Fact]
    public async Task ABlockOnAKeyThePeerDroppedDoesNotBlockThePeerAndKeepsTheKeyFromComingBack()
    {
        var (_, first) = PeerJws.GenerateKey();
        var (_, second) = PeerJws.GenerateKey();
        var document = new PeerIdentityDocument { Address = _person.Address, ProtocolVersions = [1], Keys = [first, second] };
        _network.Serve(_person.Address, document);
        var peer = await _home.LinkToAsync(_person);
        _network.Serve(_person.Address, document with { Keys = [second] });
        (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(second);
        var held = await PinnedKeysAsync(databases.Home);
        held.Should().BeEquivalentTo(
            [(first.Kid, (string?)null, true), (second.Kid, (string?)null, false)], "no announcement links the two");
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();

        var block = await blocks.BlockAsync(first.Kid, default);

        (await _home.FindAsync(_person.Address)).Peer!.Keys.Should().Equal(
            [second], "the key in use does not descend from the one the peer dropped");
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
        (await _home.ReconcileAsync(_person.Address)).Peer.Should().NotBeNull();
        (await _home.ReviewAsync(peer.Id)).Review!.BlockedKeyIds.Should().Equal(first.Kid);

        _network.Serve(_person.Address, document);
        (await _home.ReconcileAsync(_person.Address)).Should().Be(
            PeerLookup.Refused(PeerRefusal.DocumentBlocked), "a document that presents the blocked key is not applied");
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);

        await blocks.RemoveAsync(block.Id, default);
        (await _home.ReconcileAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Suspended));
        (await _home.ListAsync()).Single().SuspensionReason.Should().Be(
            PeerSuspensionReason.RetiredKeyReturned, "with or without a block, a dropped key does not come back by itself");
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(held);
    }

    [Fact]
    public async Task AnAnnouncementSignedUnderAnOversizedKeyIdIsPassedOverByAPinAndAReinstatement()
    {
        var (strangersPrivate, _) = PeerJws.GenerateKey();
        var document = (await _person.DocumentAsync())!;
        var key = document.Keys.Single();
        var oversized = PeerKeyAnnouncements.Sign(strangersPrivate, new string('k', 65), _person.Address, key, Start);
        _network.Serve(_person.Address, document with { KeyAnnouncements = [oversized] });

        var peer = (await _home.PinAsync(_person.Address)).Peer!;

        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(key.Kid, (string?)null, false)], "the signer's id is longer than the column a key id is stored in");
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
        (await _home.ReinstateAsync(peer.Id, [key.Kid])).Peer.Should().BeEquivalentTo(peer);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(key.Kid, (string?)null, false)]);
    }

    [Fact]
    public async Task WhatADocumentClaimsAboutAKeyAlreadyPinnedIsJudgedWithThatDocumentAndKeptOnlyByAReinstatement()
    {
        var peer = await _home.LinkToAsync(_person);
        var pinned = (await _person.DocumentAsync())!;
        var key = pinned.Keys.Single();
        var (strangersPrivate, strangers) = PeerJws.GenerateKey();
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();
        var block = await blocks.BlockAsync(strangers.Kid, default);

        // Whoever answers at the peer's address says a blocked key announced the peer's own.
        _network.Serve(_person.Address, pinned with
        {
            KeyAnnouncements = [PeerKeyAnnouncements.Sign(strangersPrivate, strangers.Kid, _person.Address, key, Start)],
        });

        (await _home.ReconcileAsync(_person.Address)).Should().Be(
            PeerLookup.Refused(PeerRefusal.DocumentBlocked), "the document is refused: the key has no parent stored, so the claim is read");
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(key.Kid, (string?)null, false)], "a claim nothing verifies does not rewrite where a pinned key came from");
        (await _home.FindAsync(_person.Address)).Peer.Should().BeEquivalentTo(peer, "so the peer stands as it did");

        await blocks.RemoveAsync(block.Id, default);
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
        (await _home.ReinstateAsync(peer.Id, [key.Kid])).Peer.Should().BeEquivalentTo(peer);

        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(key.Kid, strangers.Kid, false)], "the operator accepted the document, as an owner's first approval would");
        await blocks.BlockAsync(strangers.Kid, default);
        (await _home.FindAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Blocked);
    }

    [Fact]
    public async Task AKeyHeldOnlyBecauseItLedToAPinnedKeySuspendsThePeerWhenADocumentListsIt()
    {
        var (firstPrivate, first) = PeerJws.GenerateKey();
        var (secondPrivate, second) = PeerJws.GenerateKey();
        var (_, third) = PeerJws.GenerateKey();
        var document = new PeerIdentityDocument
        {
            Address = _person.Address,
            ProtocolVersions = [1],
            Keys = [third],
            KeyAnnouncements =
            [
                PeerKeyAnnouncements.Sign(firstPrivate, first.Kid, _person.Address, second, Start),
                PeerKeyAnnouncements.Sign(secondPrivate, second.Kid, _person.Address, third, Start),
            ],
        };
        _network.Serve(_person.Address, document);
        await _home.LinkToAsync(_person);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(second.Kid, first.Kid, true), (third.Kid, second.Kid, false)]);

        _network.Serve(_person.Address, document with { Keys = [second, third] });

        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(PeerRefusal.Suspended);
        (await _home.ListAsync()).Single().SuspensionReason.Should().Be(
            PeerSuspensionReason.RetiredKeyReturned, "the key was never in use here, and is held as retired all the same");
    }

    [Fact]
    public async Task AKeyThePeerAnnouncedAndDoesNotListIsHeldAsWithdrawnAndSuspendsThePeerWhenADocumentListsIt()
    {
        await _home.LinkToAsync(_person);
        var first = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        var (_, withdrawn) = PeerJws.GenerateKey();
        var announcing = (await _person.DocumentAsync())! with
        {
            KeyAnnouncements = [PeerKeyAnnouncements.Sign(first.Pkcs8PrivateKey, first.KeyId, _person.Address, withdrawn, Start)],
        };
        _network.Serve(_person.Address, announcing);

        (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(first.PublicKey);
        var held = await PinnedKeysAsync(databases.Home);
        held.Should().BeEquivalentTo(
            [(first.KeyId, (string?)null, false), (withdrawn.Kid, first.KeyId, true)],
            "a server goes on publishing the announcement of a key it withdrew, so a reader that passed over it would take the key later");

        // Whoever holds the withdrawn key answers at the peer's address and lists it, under the announcement that is still good.
        _network.Serve(_person.Address, announcing with { Keys = [first.PublicKey, withdrawn] });

        (await _home.ReconcileAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Suspended));
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.SuspensionReason == PeerSuspensionReason.RetiredKeyReturned && p.KeyIds.Single() == first.KeyId);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(held, "the withdrawn key is not pinned");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWithdrawnKeyIsRecordedWhateverIsBlockedAndNeverComesIntoUseOnceTheBlockIsLifted(bool blockedBeforeItIsRead)
    {
        var peer = await _home.LinkToAsync(_person);
        var first = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        var (_, withdrawn) = PeerJws.GenerateKey();
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();
        var announcing = (await _person.DocumentAsync())! with
        {
            KeyAnnouncements = [PeerKeyAnnouncements.Sign(first.Pkcs8PrivateKey, first.KeyId, _person.Address, withdrawn, Start)],
        };
        (string, string?, bool)[] held = [(first.KeyId, null, false), (withdrawn.Kid, first.KeyId, true)];
        _network.Serve(_person.Address, announcing);

        PeerKeyBlock block;
        if (blockedBeforeItIsRead)
        {
            block = await blocks.BlockAsync(withdrawn.Kid, default);
            (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(first.PublicKey);
        }
        else
        {
            (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(first.PublicKey);
            block = await blocks.BlockAsync(withdrawn.Kid, default);
        }

        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(held, "a withdrawn key is recorded whatever the block list says");
        (await _home.FindAsync(_person.Address)).Peer!.Keys.Should().Equal(
            [first.PublicKey], "the key in use does not descend from the one the peer withdrew");

        // The operator suspends and reinstates all the same; the withdrawn key is recorded again from the accepted document.
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
        (await _home.ReinstateAsync(peer.Id, [first.KeyId])).Peer!.Keys.Should().Equal(first.PublicKey);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(held);
        (await _home.ReconcileAsync(_person.Address)).Peer.Should().NotBeNull();

        // Whoever holds the withdrawn key answers at the peer's address and lists it.
        _network.Serve(_person.Address, announcing with { Keys = [first.PublicKey, withdrawn] });
        (await _home.ReconcileAsync(_person.Address)).Refusal.Should().Be(
            PeerRefusal.DocumentBlocked, "while the key is blocked, a document that presents it is not applied");
        (await _home.FindAsync(_person.Address)).Peer!.Keys.Should().Equal(first.PublicKey);

        await blocks.RemoveAsync(block.Id, default);

        (await _home.ReconcileAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Suspended));
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.SuspensionReason == PeerSuspensionReason.RetiredKeyReturned && p.KeyIds.Single() == first.KeyId);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(held, "lifting the block lets no withdrawn key into use");
    }

    [Fact]
    public async Task AReinstatementLeavesNoKeyUnderAParentItRemoved()
    {
        var peer = await _home.LinkToAsync(_person);
        var first = peer.Keys.Single();
        var second = await _person.Services.GetRequiredService<PeerSigningKeyStore>().AnnounceNewKeyAsync(_person.Address, default);
        (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().BeEquivalentTo([first, second]);
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();
        var block = await blocks.BlockAsync(first.Kid, default);
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();

        // The peer starts over on a fresh key, and announces under it the second of the keys it had.
        var (freshPrivate, fresh) = PeerJws.GenerateKey();
        _network.Serve(_person.Address, new PeerIdentityDocument
        {
            Address = _person.Address,
            ProtocolVersions = [1],
            Keys = [fresh],
            KeyAnnouncements = [PeerKeyAnnouncements.Sign(freshPrivate, fresh.Kid, _person.Address, second, Start)],
        });

        (await _home.ReinstateAsync(peer.Id, [fresh.Kid])).Peer!.Keys.Should().Equal(
            [fresh], "the answer is what was committed: the suspension is lifted and nothing held is blocked");

        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(
            [(fresh.Kid, (string?)null, false), (second.Kid, fresh.Kid, true)],
            "the withdrawn key is held under the key whose announcement it was read from, not under the parent it had");
        await EveryParentIsAKeyHeldAsync();
        (await blocks.ListAsync(default)).Should().Equal(block);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
    }

    /// <summary>
    /// No key row names as its parent a key the peer has no row for. The paths that call this read
    /// no document that names a signer whose key it does not carry, which is the one case where a
    /// parent is kept as an id alone.
    /// </summary>
    private async Task EveryParentIsAKeyHeldAsync()
    {
        var held = await PinnedKeysAsync(databases.Home);
        held.Where(k => k.AnnouncedUnder is not null).Select(k => k.AnnouncedUnder)
            .Should().BeSubsetOf(held.Select(k => k.KeyId));
    }

    [Fact]
    public async Task AWithdrawnKeyIsRecordedAtAFirstPinAndKeptByAReinstatementAndOnlyForAnAnnouncementThatVerifies()
    {
        var (firstPrivate, first) = PeerJws.GenerateKey();
        var (strangersPrivate, _) = PeerJws.GenerateKey();
        var (_, withdrawn) = PeerJws.GenerateKey();
        var (_, claimed) = PeerJws.GenerateKey();
        _network.Serve(_person.Address, new PeerIdentityDocument
        {
            Address = _person.Address,
            ProtocolVersions = [1],
            Keys = [first],
            KeyAnnouncements =
            [
                PeerKeyAnnouncements.Sign(firstPrivate, first.Kid, _person.Address, withdrawn, Start),
                PeerKeyAnnouncements.Sign(strangersPrivate, first.Kid, _person.Address, claimed, Start),
            ],
        });

        var peer = await _home.LinkToAsync(_person);

        var held = await PinnedKeysAsync(databases.Home);
        held.Should().BeEquivalentTo(
            [(first.Kid, (string?)null, false), (withdrawn.Kid, first.Kid, true)],
            "the listed key signed one announcement; the other only names it, and a claim records no key");
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
        (await _home.ReinstateAsync(peer.Id, [first.Kid])).Peer.Should().BeEquivalentTo(peer);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(held);
    }

    [Fact]
    public async Task AnOperatorsSuspensionOfASuspendedPeerStopsAReinstatementBegunBeforeIt()
    {
        var peer = await _home.LinkToAsync(_person);
        var document = await SuspendPersonAtHomeAsync();
        var (asked, answer) = AnswerWhenToldWith(document);

        _home.Clock.Advance(TimeSpan.FromHours(1));
        var reinstating = _home.ReinstateAsync(peer.Id, [document.Keys.Single().Kid]);
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
        answer.SetResult();

        (await reinstating).Should().Be(
            PeerLookup.Refused(PeerRefusal.ChangedMeanwhile), "the second operator was told the peer is suspended, and it is");
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended
            && p.SuspensionReason == PeerSuspensionReason.KeyChanged
            && p.SuspendedAt == Start.UtcDateTime,
            "the row is the only record of what the peer's document showed and when");
    }

    [Fact]
    public async Task ABlockMadeWhileAReinstatementReadsTheDocumentIsJudgedBeforeTheSuspensionIsLifted()
    {
        var peer = await _home.LinkToAsync(_person);
        var document = await SuspendPersonAtHomeAsync();
        var shown = document.Keys.Single().Kid;
        var (asked, answer) = AnswerWhenToldWith(document);

        var reinstating = _home.ReinstateAsync(peer.Id, [shown]);
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        await _home.InScopeAsync(s => s.GetRequiredService<PeerKeyBlocks>().BlockAsync(shown, default));
        answer.SetResult();

        (await reinstating).Should().Be(PeerLookup.Refused(PeerRefusal.DocumentBlocked));
        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.Status == PeerStatus.Suspended && p.KeyIds.Single() == peer.Keys.Single().Kid);
    }

    [Theory]
    [InlineData("pin", PeerPolicy.Off)]
    [InlineData("pin", PeerPolicy.ListedOnly)]
    [InlineData("refresh", PeerPolicy.Off)]
    [InlineData("refresh", PeerPolicy.ListedOnly)]
    [InlineData("reinstate", PeerPolicy.Off)]
    [InlineData("reinstate", PeerPolicy.ListedOnly)]
    public async Task APolicyChangeMadeWhileAPeerIsBeingWrittenWaitsAndTheAnswerIsWhatWasStored(
        string path, PeerPolicy policy)
    {
        Func<Task<PeerLookup>> act = () => _home.PinAsync(_person.Address);
        if (path != "pin")
        {
            var peer = await _home.LinkToAsync(_person);
            act = () => _home.ReconcileAsync(_person.Address);
            if (path == "reinstate")
            {
                var shown = (await SuspendPersonAtHomeAsync()).Keys.Single().Kid;
                act = () => _home.ReinstateAsync(peer.Id, [shown]);
            }
        }

        Task<PeerLookup> acting;
        Task<PlatformPolicy> changing;
        await using (var holder = new NpgsqlConnection(databases.Home.SuperuserConnectionString))
        {
            await holder.OpenAsync();
            await using var held = await holder.BeginTransactionAsync();
            // Reads of the keys pass and the first write of one waits, which is after the peer was judged.
            await using (var hold = new NpgsqlCommand("LOCK TABLE peer_keys IN SHARE MODE", holder, held))
                await hold.ExecuteNonQueryAsync();

            acting = act();
            await PostgresLockWaits.UntilBlockedAsync(databases.Home.SuperuserConnectionString, acting);
            changing = _home.SetPolicyAsync(policy);
            await PostgresLockWaits.UntilWaitingAsync(databases.Home.SuperuserConnectionString, 2, acting, changing);
        }

        (await acting).Refusal.Should().BeNull("the peer was judged under the policy that was in force until the commit");
        (await changing).PeerPolicy.Should().Be(policy);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
        (await _home.FindAsync(_person.Address)).Should().Be(PeerLookup.Refused(
            policy == PeerPolicy.Off ? PeerRefusal.PolicyOff : PeerRefusal.NotListed));
    }

    [Fact]
    public async Task TwoReinstatementsAtTheSameMomentLiftTheSuspensionOnce()
    {
        var peer = await _home.LinkToAsync(_person);
        var shown = (await SuspendPersonAtHomeAsync()).Keys.Single().Kid;
        var anotherProcess = Server(databases.Home, "home.example");

        var outcomes = await Task.WhenAll(
            _home.ReinstateAsync(peer.Id, [shown]),
            anotherProcess.ReinstateAsync(peer.Id, [shown]),
            _home.ReinstateAsync(peer.Id, [shown]),
            anotherProcess.ReinstateAsync(peer.Id, [shown]));

        outcomes.Where(o => o.Peer is not null).Should().ContainSingle()
            .Which.Peer!.Keys.Select(k => k.Kid).Should().Equal(shown);
        outcomes.Where(o => o.Peer is null).Select(o => o.Refusal).Should().OnlyContain(
            refusal => refusal == PeerRefusal.ChangedMeanwhile || refusal == PeerRefusal.NotSuspended);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(shown, (string?)null, false)]);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Active);
    }

    [Fact]
    public async Task AnApprovalOfAPeerThatIsBlockedOrSuspendedAsksItForNothing()
    {
        var peer = await _home.LinkToAsync(_person);
        var blocks = _home.Services.CreateScope().ServiceProvider.GetRequiredService<PeerKeyBlocks>();
        var block = await blocks.BlockAsync(peer.Keys.Single().Kid, default);
        var sentBefore = _network.Requests.Count;

        (await _home.PinAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Blocked));
        _network.Requests.Should().HaveCount(sentBefore, "a peer blocked by its key is not asked for its document");

        await blocks.RemoveAsync(block.Id, default);
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();

        (await _home.PinAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Suspended));
        _network.Requests.Should().HaveCount(sentBefore, "nor is a suspended one");
    }

    [Fact]
    public async Task ARefreshThatFoundThePeerChangedIsAnsweredAndAuditedAsHavingAppliedNothing()
    {
        var peer = await _home.LinkToAsync(_person);
        var audit = new Mock<IAuthAuditService>();
        var (asked, answer) = AnswerWhenToldWith((await _person.DocumentAsync())!);

        var refreshing = _home.InScopeAsync(s => Controller(s, audit.Object).Refresh(peer.Id, default));
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
        answer.SetResult();

        Conflict(await refreshing).Should().Be("changed_meanwhile");
        audit.Verify(a => a.LogInstanceWideAsync(
            AuthAuditEventType.PeerRefreshed,
            false,
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            "changed_meanwhile",
            It.Is<string>(details => details.Contains(peer.Id.ToString())),
            It.Is<AuthAuditActor>(actor => actor != null)), Times.Once);
    }

    /// <summary>
    /// PeerKeyWritersGuardTests names the members that write <c>peer_keys</c>. Each is reached here,
    /// on every path that leads to it, and each time the peer's keys change so does the revision of
    /// its row, which is all a refresh or a reinstatement decided earlier is compared with.
    /// </summary>
    [Fact]
    public async Task EveryPathThatChangesAPeersKeysChangesTheRevisionOfItsRow()
    {
        var peer = await _home.LinkToAsync(_person);
        var keys = _person.Services.GetRequiredService<PeerSigningKeyStore>();
        var first = await keys.GetSigningKeyAsync(default);

        async Task<(string Revision, string Keys)> StateAsync()
        {
            await using var db = TestContexts.Context(databases.Home.AppConnectionString);
            var revision = await db.Database.SqlQuery<string>($"""SELECT xmin::text AS "Value" FROM peers""").SingleAsync();
            var rows = await db.PeerKeys.AsNoTracking()
                .OrderBy(k => k.KeyId)
                .Select(k => k.KeyId + "<" + k.AnnouncedUnderKeyId + (k.RetiredAt == null ? " in use" : " retired"))
                .ToListAsync();
            return (revision, string.Join(", ", rows));
        }

        async Task ChangesBothAsync(string path, Func<Task> act)
        {
            var before = await StateAsync();
            await act();
            var after = await StateAsync();
            after.Keys.Should().NotBe(before.Keys, $"{path} is here because it writes the peer's keys");
            after.Revision.Should().NotBe(before.Revision, $"{path} changed the peer's keys");
            await EveryParentIsAKeyHeldAsync();
        }

        await EveryParentIsAKeyHeldAsync();

        await ChangesBothAsync("a refresh that pins an announced key", async () =>
        {
            await keys.AnnounceNewKeyAsync(_person.Address, default);
            (await _home.ReconcileAsync(_person.Address)).Peer.Should().NotBeNull();
        });
        await ChangesBothAsync("a refresh that retires a key", async () =>
        {
            await RetireSigningKeyAsync(databases.Person, first.KeyId);
            (await _home.ReconcileAsync(_person.Address)).Peer.Should().NotBeNull();
        });
        await ChangesBothAsync("a refresh that records a withdrawn key", async () =>
        {
            var inUse = await keys.GetSigningKeyAsync(default);
            var document = (await _person.DocumentAsync())!;
            _network.Serve(_person.Address, document with
            {
                KeyAnnouncements =
                [
                    .. document.KeyAnnouncements,
                    PeerKeyAnnouncements.Sign(inUse.Pkcs8PrivateKey, inUse.KeyId, _person.Address, PeerJws.GenerateKey().PublicKey, Start),
                ],
            });
            (await _home.ReconcileAsync(_person.Address)).Peer.Should().NotBeNull();
        });
        await ChangesBothAsync("a reinstatement", async () =>
        {
            await TruncateSigningKeysAsync(databases.Person);
            _person.Reconnect();
            var fresh = (await _person.DocumentAsync())!.Keys.Single().Kid;
            (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
            (await _home.ReinstateAsync(peer.Id, [fresh])).Peer.Should().NotBeNull();
        });
    }

    /// <summary>
    /// Serves <paramref name="document"/> at the person's address, but not before the second task
    /// is completed; the first completes when the document is asked for.
    /// </summary>
    private (TaskCompletionSource Asked, TaskCompletionSource Answer) AnswerWhenToldWith(PeerIdentityDocument document)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _network.Serve(_person.Address, async (_, _) =>
        {
            asked.TrySetResult();
            await answer.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(document)) };
        });
        return (asked, answer);
    }

    /// <summary>A key with the private half that signs with it.</summary>
    private sealed record KeyPair(byte[] Private, PeerJwk Public);

    /// <summary>
    /// A document of the person's server that lists one key, with the announcements that lead to it
    /// from <paramref name="from"/> through <paramref name="keyChanges"/> new keys, and that key.
    /// </summary>
    private (PeerIdentityDocument Document, KeyPair Newest) After(KeyPair from, int keyChanges)
    {
        var announcements = new List<string>();
        for (var change = 0; change < keyChanges; change++)
        {
            var (privateKey, publicKey) = PeerJws.GenerateKey();
            announcements.Add(PeerKeyAnnouncements.Sign(from.Private, from.Public.Kid, _person.Address, publicKey, Start));
            from = new KeyPair(privateKey, publicKey);
        }

        return (
            new PeerIdentityDocument
            {
                Address = _person.Address,
                ProtocolVersions = [1],
                Keys = [from.Public],
                KeyAnnouncements = announcements,
            },
            from);
    }

    /// <summary>
    /// Makes the person's server a peer of the home server and has it change keys until the home
    /// server holds <paramref name="rows"/> keys for it. Returns the peer and the key in use.
    /// </summary>
    private async Task<(Peer Peer, KeyPair InUse)> PeerWithKeysHeldAsync(int rows)
    {
        var peer = await _home.LinkToAsync(_person);
        var first = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        var inUse = new KeyPair(first.Pkcs8PrivateKey, first.PublicKey);
        for (var held = 1; held < rows;)
        {
            var keyChanges = Math.Min(PeerKeyAnnouncements.MaxPerDocument, rows - held);
            (var document, inUse) = After(inUse, keyChanges);
            _network.Serve(_person.Address, document);
            (await _home.ReconcileAsync(_person.Address)).Peer!.Keys.Should().Equal(inUse.Public);
            held += keyChanges;
        }

        (await PinnedKeysAsync(databases.Home)).Should().HaveCount(rows);
        return (peer, inUse);
    }

    [Fact]
    public async Task AKeyOnlyClaimedToHaveLedToAnAcceptedOneAndAWithdrawnKeyCountTowardWhatOnePeerMayHave()
    {
        var (peer, inUse) = await PeerWithKeysHeldAsync(PeerDirectory.MaxKeysPerPeer - 1);
        var (parentsPrivate, parent) = PeerJws.GenerateKey();
        var (grandparentsPrivate, grandparent) = PeerJws.GenerateKey();
        var (_, extra) = PeerJws.GenerateKey();
        var (_, withdrawn) = PeerJws.GenerateKey();
        var document = new PeerIdentityDocument
        {
            Address = _person.Address,
            ProtocolVersions = [1],
            Keys = [inUse.Public, extra],
            KeyAnnouncements = [PeerKeyAnnouncements.Sign(parentsPrivate, parent.Kid, _person.Address, extra, Start)],
        };
        string[] accepted = [inUse.Public.Kid, extra.Kid];
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();

        // With its own announcement in the document, the key said to have announced the new one is known and would be a row.
        _network.Serve(_person.Address, document with
        {
            KeyAnnouncements =
            [
                .. document.KeyAnnouncements,
                PeerKeyAnnouncements.Sign(grandparentsPrivate, grandparent.Kid, _person.Address, parent, Start),
            ],
        });
        (await _home.ReinstateAsync(peer.Id, accepted)).Refusal.Should().Be(
            PeerRefusal.TooManyKeys, "no key this server holds signed that announcement, and the key it carries is held all the same");
        (await PinnedKeysAsync(databases.Home)).Should().HaveCount(PeerDirectory.MaxKeysPerPeer - 1);

        _network.Serve(_person.Address, document);
        (await _home.ReinstateAsync(peer.Id, accepted)).Peer!.Keys.Should().BeEquivalentTo([inUse.Public, extra]);
        (await PinnedKeysAsync(databases.Home)).Should().HaveCount(PeerDirectory.MaxKeysPerPeer);

        _network.Serve(_person.Address, document with
        {
            KeyAnnouncements =
            [
                .. document.KeyAnnouncements,
                PeerKeyAnnouncements.Sign(inUse.Private, inUse.Public.Kid, _person.Address, withdrawn, Start),
            ],
        });
        (await _home.ReconcileAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Suspended));
        (await _home.ListAsync()).Single().SuspensionReason.Should().Be(
            PeerSuspensionReason.KeyLimitReached, "a withdrawn key is a row like any other");
        (await PinnedKeysAsync(databases.Home)).Should().HaveCount(PeerDirectory.MaxKeysPerPeer);
    }

    [Fact]
    public async Task AReinstatementThatOnlyAWithdrawnKeyTakesPastTheLimitIsRefused()
    {
        var (peer, inUse) = await PeerWithKeysHeldAsync(PeerDirectory.MaxKeysPerPeer);
        var (_, withdrawn) = PeerJws.GenerateKey();
        var document = new PeerIdentityDocument { Address = _person.Address, ProtocolVersions = [1], Keys = [inUse.Public] };
        (await _home.SuspendAsync(peer.Id)).Should().BeTrue();
        var held = await PinnedKeysAsync(databases.Home);

        _network.Serve(_person.Address, document with
        {
            KeyAnnouncements = [PeerKeyAnnouncements.Sign(inUse.Private, inUse.Public.Kid, _person.Address, withdrawn, Start)],
        });
        (await _home.ReinstateAsync(peer.Id, [inUse.Public.Kid])).Should().Be(PeerLookup.Refused(PeerRefusal.TooManyKeys));
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(held);
        (await _home.ListAsync()).Single().Status.Should().Be(PeerStatus.Suspended);

        _network.Serve(_person.Address, document);
        (await _home.ReinstateAsync(peer.Id, [inUse.Public.Kid])).Peer.Should().NotBeNull(
            "without the withdrawn key the peer has exactly as many as it may");
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo(held);
    }

    [Fact]
    public async Task APeerThatLeadsThroughMoreKeysThanOnePeerMayHaveIsSuspendedAndComesBackOnlyOnFewer()
    {
        var (peer, atTheLimit) = await PeerWithKeysHeldAsync(PeerDirectory.MaxKeysPerPeer);

        var (onePast, newest) = After(atTheLimit, 1);
        _network.Serve(_person.Address, onePast);
        (await _home.ReconcileAsync(_person.Address)).Should().Be(PeerLookup.Refused(PeerRefusal.Suspended));

        (await _home.ListAsync()).Single().Should().Match<PeerSummary>(p =>
            p.SuspensionReason == PeerSuspensionReason.KeyLimitReached && p.KeyIds.Single() == atTheLimit.Public.Kid);
        (await PinnedKeysAsync(databases.Home)).Should().HaveCount(PeerDirectory.MaxKeysPerPeer, "nothing was added past the limit");
        (await _home.ReinstateAsync(peer.Id, [newest.Public.Kid])).Refusal.Should().Be(
            PeerRefusal.TooManyKeys, "every key held led to this one, and none of them can be let go without a block losing its reach");
        (await PinnedKeysAsync(databases.Home)).Should().HaveCount(PeerDirectory.MaxKeysPerPeer);

        var (_, fresh) = PeerJws.GenerateKey();
        _network.Serve(_person.Address, new PeerIdentityDocument { Address = _person.Address, ProtocolVersions = [1], Keys = [fresh] });
        (await _home.ReinstateAsync(peer.Id, [fresh.Kid])).Peer!.Keys.Should().Equal(fresh);
        (await PinnedKeysAsync(databases.Home)).Should().BeEquivalentTo([(fresh.Kid, (string?)null, false)]);
    }

    [Fact]
    public async Task AnAnnouncementOvertakenByTheRetirementOfEveryKeyAddsNoKey()
    {
        var only = await _person.Services.GetRequiredService<PeerSigningKeyStore>().GetSigningKeyAsync(default);
        // The second context is the one the new key is written on, after the signing key was read.
        var store = new PeerSigningKeyStore(
            new BeforeContext(databases.Person.AppConnectionString, 2, () => RetireSigningKeyAsync(databases.Person, only.KeyId)),
            _person.Services.GetRequiredService<IDataProtectionProvider>(),
            _person.Clock);

        var announce = () => store.AnnounceNewKeyAsync(_person.Address, default);

        (await announce.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*retired*");
        (await SigningKeyCountAsync(databases.Person)).Should().Be(1);
    }

    /// <summary>Contexts on one database, with something done before the n-th is handed out.</summary>
    private sealed class BeforeContext(string connectionString, int nth, Func<Task> act) : SingleReaderDbContextFactory
    {
        private int _made;

        public override async ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _made) == nth)
                await act();
            return TestContexts.Context(connectionString);
        }
    }

    /// <summary>A request to the home server in the person's server's name, signed with a key of the caller's choosing.</summary>
    private string RequestSignedWith(byte[] privateKey, string keyId)
    {
        var now = _home.Clock.GetUtcNow().ToUnixTimeSeconds();
        return PeerJws.Sign(privateKey, keyId, PeerProtocol.RequestTokenType, new PeerRequestClaims
        {
            Iss = _person.Address,
            Aud = _home.Address,
            Iat = now,
            Exp = now + 60,
            Jti = Guid.CreateVersion7().ToString(),
            Ver = 1,
            Method = "POST",
            Path = Path,
            BodySha256 = PeerRequestClaims.Hash(Body),
            ContentType = Json,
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

    /// <summary>A server that lost every key, as after a restore from before it had one.</summary>
    private static async Task TruncateSigningKeysAsync(TestDatabase database)
    {
        await using var db = TestContexts.Context(database.AppConnectionString);
        await db.PeerSigningKeys.ExecuteDeleteAsync();
    }
}
