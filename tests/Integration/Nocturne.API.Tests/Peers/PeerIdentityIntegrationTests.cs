using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nocturne.API.Models.Peers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Peers;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Peers;

/// <summary>
/// The identity document and the operator's peer settings over HTTP, through tenant resolution and
/// authorization, and a second server that reads the running API's document from its port.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class PeerIdentityIntegrationTests : ApiIntegrationTestBase
{
    private const string AdminRoute = "/api/v4/admin/peers";
    private const string PolicyRoute = "/api/v4/admin/platform-policy";

    public PeerIdentityIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    /// <summary>
    /// What the API's configured base domain makes its address. The fixture listens elsewhere, on
    /// plain HTTP at a port of its own, so no request it serves names this address as its host.
    /// </summary>
    private string Address =>
        $"https://{Fixture.Services.GetRequiredService<IOptions<BaseDomainOptions>>().Value.BaseDomain}";

    public override async Task DisposeAsync()
    {
        await using (var db = await Fixture.Services.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync())
        {
            await db.Peers.ExecuteDeleteAsync();
            await db.PeerAddressRules.ExecuteDeleteAsync();
            await db.PeerKeyBlocks.ExecuteDeleteAsync();
            await db.PeerRequestNonces.ExecuteDeleteAsync();
        }

        await base.DisposeAsync();
    }

    [Fact]
    public async Task TheApexServesTheDocumentWithNoCredentials()
    {
        using var apex = Fixture.CreateApexClient();

        using var response = await apex.GetAsync(PeerProtocol.IdentityDocumentPath);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoCache.Should().BeTrue("a retired key must not live on in a cache on the way");
        response.Headers.CacheControl.Public.Should().BeFalse();
        var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        document.GetProperty("address").GetString().Should().Be(Address);
        document.GetProperty("protocol_versions").EnumerateArray().Select(v => v.GetInt32()).Should().Equal(1);
        document.GetProperty("key_announcements").GetArrayLength().Should().Be(0);
        var key = document.GetProperty("keys").EnumerateArray().Should().ContainSingle().Subject;
        key.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["kty", "crv", "x", "y", "kid", "alg", "use"]);
        key.GetProperty("alg").GetString().Should().Be("ES256");
    }

    [Theory]
    [InlineData("X-Forwarded-Host", "attacker.example")]
    [InlineData("X-Forwarded-Proto", "http")]
    [InlineData("Host", "attacker.example")]
    public async Task TheAddressDoesNotFollowWhatTheRequestSaysItsHostIs(string header, string value)
    {
        using var apex = Fixture.CreateApexClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, PeerProtocol.IdentityDocumentPath);
        request.Headers.TryAddWithoutValidation(header, value).Should().BeTrue();

        using var response = await apex.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<PeerIdentityDocument>())!.Address.Should().Be(Address);
    }

    [Fact]
    public async Task ASitesHostAndAHostOfNoSiteAnswerWithTheServersDocument()
    {
        using var apex = Fixture.CreateApexClient();
        using var noSite = Fixture.CreateApexClient();
        noSite.DefaultRequestHeaders.Host = Fixture.TenantHost.Replace(ApiIntegrationTestFixture.TenantSlug, "no-such-site");

        var fromApex = await apex.GetStringAsync(PeerProtocol.IdentityDocumentPath);

        (await ApiClient.GetStringAsync(PeerProtocol.IdentityDocumentPath)).Should().Be(fromApex);
        (await noSite.GetStringAsync(PeerProtocol.IdentityDocumentPath)).Should().Be(fromApex);
    }

    [Fact]
    public async Task UnderOffThereIsNoDocumentUntilTheOperatorTurnsPeersOnAgain()
    {
        using var apex = Fixture.CreateApexClient();
        using var admin = InstanceKeyClient();
        try
        {
            using var off = await admin.PutAsJsonAsync(PolicyRoute, new { peerPolicy = "off" });
            off.StatusCode.Should().Be(HttpStatusCode.OK);
            (await off.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("peerPolicy").GetString().Should().Be("off");

            using var none = await apex.GetAsync(PeerProtocol.IdentityDocumentPath);
            none.StatusCode.Should().Be(HttpStatusCode.NotFound);

            using var listed = await admin.PutAsJsonAsync(PolicyRoute, new { peerPolicy = "listed_only" });
            (await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("peerPolicy").GetString().Should().Be("listed_only");
            using var served = await apex.GetAsync(PeerProtocol.IdentityDocumentPath);
            served.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            using var open = await admin.PutAsJsonAsync(PolicyRoute, new { peerPolicy = "open" });
            open.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var policy = await admin.GetAsync(PolicyRoute);
        (await policy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("peerPolicy").GetString().Should().Be("open");
    }

    [Fact]
    public async Task OnlyAPlatformAdminReadsAndSetsTheOperatorsLists()
    {
        using var anonymous = Fixture.CreateApexClient();
        using var admin = InstanceKeyClient();

        using (var refused = await anonymous.GetAsync(AdminRoute))
            refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using (var owner = await AuthenticatedClient.GetAsync($"{AdminRoute}/address-rules"))
            owner.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a site's owner is not the server's operator");

        using (var invalid = await admin.PutAsJsonAsync(
                   $"{AdminRoute}/address-rules", new { address = "person.example/site", disposition = "blocked" }))
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var set = await admin.PutAsJsonAsync(
            $"{AdminRoute}/address-rules", new { address = "https://Person.Example/", disposition = "blocked" });
        set.StatusCode.Should().Be(HttpStatusCode.OK);
        var rule = await set.Content.ReadFromJsonAsync<JsonElement>();
        rule.GetProperty("address").GetString().Should().Be("https://person.example");
        rule.GetProperty("disposition").GetString().Should().Be("blocked");

        var rules = await admin.GetFromJsonAsync<JsonElement>($"{AdminRoute}/address-rules");
        rules.EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("id").GetGuid().Should().Be(rule.GetProperty("id").GetGuid());
        (await admin.GetFromJsonAsync<JsonElement>(AdminRoute)).GetArrayLength().Should().Be(0);

        var keyId = PeerJws.GenerateKey().PublicKey.Kid;
        using (var owner = await AuthenticatedClient.PutAsJsonAsync($"{AdminRoute}/key-blocks", new { keyId }))
            owner.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using (var cutOff = await admin.PutAsJsonAsync($"{AdminRoute}/key-blocks", new { keyId = keyId[..^1] }))
            cutOff.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a copy of a key id that lost a character blocks nothing");
        using (var blocked = await admin.PutAsJsonAsync($"{AdminRoute}/key-blocks", new { keyId }))
        {
            blocked.StatusCode.Should().Be(HttpStatusCode.OK);
            var block = await blocked.Content.ReadFromJsonAsync<JsonElement>();
            (await admin.GetFromJsonAsync<JsonElement>($"{AdminRoute}/key-blocks")).EnumerateArray().Should().ContainSingle()
                .Which.GetProperty("keyId").GetString().Should().Be(keyId);
            using var unblocked = await admin.DeleteAsync($"{AdminRoute}/key-blocks/{block.GetProperty("id").GetGuid()}");
            unblocked.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var removed = await admin.DeleteAsync($"{AdminRoute}/address-rules/{rule.GetProperty("id").GetGuid()}"))
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using (var gone = await admin.DeleteAsync($"{AdminRoute}/address-rules/{rule.GetProperty("id").GetGuid()}"))
            gone.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using (var listedOnly = await admin.PutAsJsonAsync(PolicyRoute, new { peerPolicy = "listed_only" }))
            listedOnly.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var open = await admin.PutAsJsonAsync(PolicyRoute, new { peerPolicy = "open" }))
            open.StatusCode.Should().Be(HttpStatusCode.OK);

        (await AuditedAsync("peer_address_rule_set")).Should().ContainSingle()
            .Which.Details.Should().Contain("https://person.example").And.Contain("blocked");
        (await AuditedAsync("peer_address_rule_removed")).Should().ContainSingle()
            .Which.Details.Should().Contain("https://person.example");
        (await AuditedAsync("peer_key_blocked")).Should().ContainSingle().Which.Details.Should().Contain(keyId);
        (await AuditedAsync("peer_key_unblocked")).Should().ContainSingle().Which.Details.Should().Contain(keyId);
        (await AuditedAsync("peer_policy_changed")).Select(row => row.Details).Should().SatisfyRespectively(
            first => first.Should().Contain("\"to\": \"listed_only\"").And.Contain("\"from\": \"open\""),
            second => second.Should().Contain("\"to\": \"open\"").And.Contain("\"from\": \"listed_only\""));
        (await AuditedAsync("peer_key_blocked")).Single().Should().Match<AuditedAttempt>(row =>
            row.Success && row.Error == null && row.ActorCredential!.StartsWith("InstanceKey"));
    }

    [Fact]
    public async Task ASecondServerReadsTheRunningApisDocumentPinsItAndVerifiesWhatTheApiSigns()
    {
        var body = "{\"people\":[]}"u8.ToArray();
        await using var second = await SecondServerAsync("second.example", new TlsEdge(Address, Fixture.ApiBaseUrl));

        var api = (await InScopeAsync(second, s => s.GetRequiredService<PeerDirectory>().PinAsync(Address, default))).Peer!;
        api.Address.Should().Be(Address);

        // The API reaches no server from here, so its half of the link is written as a pin would write it.
        var secondDocument = (await InScopeAsync(second, s => s.GetRequiredService<PeerIdentity>().GetDocumentAsync(default)))!;
        await SeedPeerAsync("https://second.example", secondDocument.Keys);
        var token = await InScopeAsync(Fixture.Services, async s =>
        {
            var peer = (await s.GetRequiredService<PeerDirectory>().FindAsync("https://second.example", default)).Peer!;
            return await s.GetRequiredService<PeerRequestSigner>().CreateTokenAsync(
                peer, new PeerOutboundRequest("POST", "/api/v4/peer/people", body, "application/json", Site: Fixture.TenantId), default);
        });

        Task<PeerRequestVerification> VerifyAsync(byte[] received) => InScopeAsync(second, s =>
            s.GetRequiredService<PeerRequestVerifier>().VerifyAsync(
                new PeerInboundRequest(token, "POST", "/api/v4/peer/people", null, received, "application/json"), default));

        (await VerifyAsync("{\"people\":[7]}"u8.ToArray())).Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        var verified = await VerifyAsync(body);
        verified.Peer.Should().BeEquivalentTo(api);
        verified.Site.Should().Be(Fixture.TenantId);
        (await VerifyAsync(body)).Refusal.Should().Be(PeerRequestRefusal.Replayed);

        using var admin = InstanceKeyClient();
        var peers = await admin.GetFromJsonAsync<JsonElement>(AdminRoute);
        var listed = peers.EnumerateArray().Should().ContainSingle().Subject;
        listed.GetProperty("address").GetString().Should().Be("https://second.example");
        listed.GetProperty("status").GetString().Should().Be("active");
        listed.GetProperty("keyIds").EnumerateArray().Select(k => k.GetString()).Should().Equal(secondDocument.Keys.Select(k => k.Kid));
    }

    [Fact]
    public async Task OnlyAPlatformAdminLiftsASuspensionAndEachAttemptIsAudited()
    {
        var (_, key) = PeerJws.GenerateKey();
        var peerId = await SeedPeerAsync("https://peer.invalid", [key], suspended: true);
        var accepted = new { keyIds = new[] { key.Kid } };
        using var anonymous = Fixture.CreateApexClient();
        using var admin = InstanceKeyClient();

        using (var refused = await anonymous.PostAsJsonAsync($"{AdminRoute}/{peerId}/reinstate", accepted))
            refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using (var owner = await AuthenticatedClient.PostAsJsonAsync($"{AdminRoute}/{peerId}/reinstate", accepted))
            owner.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a site's owner does not speak for every site on the server");
        using (var owner = await AuthenticatedClient.GetAsync($"{AdminRoute}/{peerId}/identity"))
            owner.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AuditedAsync("peer_reinstated")).Should().BeEmpty("neither of them got as far as trying");

        using (var unknown = await admin.PostAsJsonAsync($"{AdminRoute}/{Guid.CreateVersion7()}/reinstate", accepted))
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using (var none = await admin.PostAsJsonAsync($"{AdminRoute}/{peerId}/reinstate", new { keyIds = Array.Empty<string>() }))
            none.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var padded = await admin.PostAsJsonAsync($"{AdminRoute}/{peerId}/reinstate", new { keyIds = new[] { key.Kid + "=" } }))
            padded.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Nothing answers at a .invalid name, so the operator cannot be shown its document or accept it.
        using var review = await admin.GetAsync($"{AdminRoute}/{peerId}/identity");
        review.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await review.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString().Should().Be("unreachable");
        using var attempt = await admin.PostAsJsonAsync($"{AdminRoute}/{peerId}/reinstate", accepted);
        attempt.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await attempt.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString().Should().Be("unreachable");

        var audited = (await AuditedAsync("peer_reinstated")).Should().ContainSingle().Subject;
        audited.Success.Should().BeFalse();
        audited.Error.Should().Be("unreachable");
        audited.ActorCredential.Should().StartWith("InstanceKey", "the row names who tried");
        audited.Details.Should().Contain(peerId.ToString()).And.Contain(key.Kid);
        var peers = await admin.GetFromJsonAsync<JsonElement>(AdminRoute);
        peers.EnumerateArray().Should().ContainSingle().Which.GetProperty("status").GetString().Should().Be("suspended");
    }

    [Fact]
    public async Task OnlyAPlatformAdminSuspendsOrRefreshesAPeerAndEachAttemptIsAudited()
    {
        var (_, key) = PeerJws.GenerateKey();
        var peerId = await SeedPeerAsync("https://peer.invalid", [key]);
        using var anonymous = Fixture.CreateApexClient();
        using var admin = InstanceKeyClient();

        async Task<string?> ReasonAsync(HttpResponseMessage conflict)
        {
            conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
            return (await conflict.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString();
        }

        foreach (var action in new[] { "suspend", "refresh" })
        {
            using (var refused = await anonymous.PostAsync($"{AdminRoute}/{peerId}/{action}", null))
                refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            using (var owner = await AuthenticatedClient.PostAsync($"{AdminRoute}/{peerId}/{action}", null))
                owner.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a site's owner does not speak for every site on the server");
            using (var unknown = await admin.PostAsync($"{AdminRoute}/{Guid.CreateVersion7()}/{action}", null))
                unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        (await AuditedAsync("peer_suspended")).Should().BeEmpty("none of them got as far as trying");
        (await AuditedAsync("peer_refreshed")).Should().BeEmpty();

        // Nothing answers at a .invalid name, so the refresh reads no document and the peer is as it was.
        using (var unread = await admin.PostAsync($"{AdminRoute}/{peerId}/refresh", null))
            (await ReasonAsync(unread)).Should().Be("unreachable");
        using (var suspended = await admin.PostAsync($"{AdminRoute}/{peerId}/suspend", null))
            suspended.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using (var again = await admin.PostAsync($"{AdminRoute}/{peerId}/suspend", null))
            again.StatusCode.Should().Be(HttpStatusCode.NoContent, "an operator's suspension always takes effect");
        using (var notAsked = await admin.PostAsync($"{AdminRoute}/{peerId}/refresh", null))
            (await ReasonAsync(notAsked)).Should().Be("suspended");

        (await AuditedAsync("peer_suspended")).Should().SatisfyRespectively(
            made => made.Should().Match<AuditedAttempt>(row =>
                row.Success && row.Error == null && row.ActorCredential!.StartsWith("InstanceKey") && row.Details!.Contains(peerId.ToString())),
            again => again.Should().Match<AuditedAttempt>(row => row.Success && row.Error == null));
        (await AuditedAsync("peer_refreshed")).Should().SatisfyRespectively(
            unread => unread.Should().Match<AuditedAttempt>(row =>
                !row.Success && row.Error == "unreachable" && row.ActorCredential!.StartsWith("InstanceKey") && row.Details!.Contains(peerId.ToString())),
            notAsked => notAsked.Should().Match<AuditedAttempt>(row => !row.Success && row.Error == "suspended"));
        var listed = (await admin.GetFromJsonAsync<JsonElement>(AdminRoute)).EnumerateArray().Should().ContainSingle().Subject;
        listed.GetProperty("status").GetString().Should().Be("suspended");
        listed.GetProperty("suspensionReason").GetString().Should().Be("by_operator");
    }

    [Fact]
    public async Task AnOperatorsChangeMadeOnASitesHostIsAuditedForTheInstance()
    {
        using var onASitesHost = InstanceKeyClient();
        onASitesHost.DefaultRequestHeaders.Host = Fixture.TenantHost;
        var keyId = PeerJws.GenerateKey().PublicKey.Kid;

        using (var blocked = await onASitesHost.PutAsJsonAsync($"{AdminRoute}/key-blocks", new { keyId }))
            blocked.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var listedOnly = await onASitesHost.PutAsJsonAsync(PolicyRoute, new { peerPolicy = "listed_only" }))
            listedOnly.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var open = await onASitesHost.PutAsJsonAsync(PolicyRoute, new { peerPolicy = "open" }))
            open.StatusCode.Should().Be(HttpStatusCode.OK);

        (await AuditedAsync("peer_key_blocked")).Should().ContainSingle(
            "the block is the whole server's, whichever site's host the operator was on");
        (await AuditedAsync("peer_policy_changed")).Should().HaveCount(2);
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM auth_audit_log WHERE event_type LIKE 'peer_%' AND tenant_id IS NOT NULL";
        (await command.ExecuteScalarAsync()).Should().Be(0L);
    }

    [Fact]
    public async Task ANumberThatIsNoMemberOfAnEnumIsRefused()
    {
        using var admin = InstanceKeyClient();

        using (var policy = await admin.PutAsJsonAsync(PolicyRoute, new { peerPolicy = 7 }))
            policy.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var rule = await admin.PutAsJsonAsync(
                   $"{AdminRoute}/address-rules", new { address = "https://person.example", disposition = 7 }))
            rule.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await admin.GetFromJsonAsync<JsonElement>(PolicyRoute)).GetProperty("peerPolicy").GetString().Should().Be("open");
        (await admin.GetFromJsonAsync<JsonElement>($"{AdminRoute}/address-rules")).GetArrayLength().Should().Be(0);
    }

    private sealed record AuditedAttempt(bool Success, string? Error, string? ActorCredential, string? Details);

    /// <summary>The rows of one event that belong to no tenant, oldest first.</summary>
    private async Task<List<AuditedAttempt>> AuditedAsync(string eventType)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT success, error_message, actor_credential, details::text
            FROM auth_audit_log WHERE event_type = @event AND tenant_id IS NULL ORDER BY created_at
            """;
        command.Parameters.AddWithValue("event", eventType);
        var rows = new List<AuditedAttempt>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new AuditedAttempt(
                reader.GetBoolean(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return rows;
    }

    /// <summary>A peer of the API as <see cref="PeerDirectory.PinAsync"/> leaves one, and its id.</summary>
    private async Task<Guid> SeedPeerAsync(string address, IReadOnlyList<PeerJwk> keys, bool suspended = false)
    {
        var now = DateTime.UtcNow;
        var peer = new PeerEntity
        {
            Id = Guid.CreateVersion7(),
            Address = address,
            FirstLinkedAt = now,
            ProtocolVersions = [1],
            SuspendedAt = suspended ? now : null,
            SuspensionReason = suspended ? PeerSuspensionReason.KeyChanged : null,
            Keys = keys
                .Select(k => new PeerKeyEntity
                {
                    Id = Guid.CreateVersion7(), KeyId = k.Kid, Algorithm = k.Alg, PublicJwk = JsonSerializer.Serialize(k), PinnedAt = now,
                })
                .ToList(),
        };

        await using var db = await Fixture.Services.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync();
        db.Peers.Add(peer);
        await db.SaveChangesAsync();
        return peer.Id;
    }

    private static async Task<T> InScopeAsync<T>(IServiceProvider services, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>
    /// Another server's peer services over a database of its own, registered as the API registers
    /// them.
    /// </summary>
    private static async Task<ServiceProvider> SecondServerAsync(string host, IHttpClientFactory network)
    {
        var database = await SharedPostgres.CreateMigratedDatabaseAsync("peer_second");
        var configuration = new ConfigurationBuilder().Build();
        return TestContexts.BuildProvider(database.AppConnectionString, configure: services =>
        {
            services.AddSingleton<IConfiguration>(configuration);
            services.AddDataProtection().SetApplicationName("Nocturne").PersistKeysToNocturneDb();
            services.AddTransient<IPlatformPolicyRepository, PlatformPolicyRepository>();
            services.AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor());
            services.Configure<BaseDomainOptions>(options => options.BaseDomain = host);
            services.AddPeers(configuration);
            services.AddSingleton(network);
        });
    }

    /// <summary>
    /// Stands in for the edge a deployment has in front of the API, which the fixture has not: what
    /// is sent to the API's address reaches the port the fixture listens on.
    /// </summary>
    private sealed class TlsEdge(string address, string listensAt) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(PeerHttpClient.Name);
            return new HttpClient(new ToTheFixture(address, listensAt), disposeHandler: true);
        }

        private sealed class ToTheFixture(string address, string listensAt) : DelegatingHandler(new SocketsHttpHandler())
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.RequestUri!.GetLeftPart(UriPartial.Authority) != address)
                    throw new HttpRequestException($"Nothing answers at {request.RequestUri.Host}.");

                request.RequestUri = new Uri(listensAt + request.RequestUri.PathAndQuery);
                return base.SendAsync(request, ct);
            }
        }
    }

    private HttpClient InstanceKeyClient()
    {
        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Add("X-Instance-Key", HashUtils.Sha256Hex(ApiIntegrationTestFixture.InstanceKey));
        client.DefaultRequestHeaders.Add("X-Instance-Service", "nocturne-billing");
        return client;
    }
}
