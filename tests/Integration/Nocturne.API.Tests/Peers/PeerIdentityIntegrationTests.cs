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

        using (var removed = await admin.DeleteAsync($"{AdminRoute}/address-rules/{rule.GetProperty("id").GetGuid()}"))
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using (var gone = await admin.DeleteAsync($"{AdminRoute}/address-rules/{rule.GetProperty("id").GetGuid()}"))
            gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ASecondServerReadsTheRunningApisDocumentPinsItAndVerifiesWhatTheApiSigns()
    {
        var body = "{\"people\":[]}"u8.ToArray();
        await using var second = await SecondServerAsync("second.example", new TlsEdge(Address, Fixture.ApiBaseUrl));

        var fetched = await InScopeAsync(second, s => s.GetRequiredService<PeerIdentityClient>().FetchAsync(Address, default));
        fetched.Failure.Should().BeNull();
        var api = (await InScopeAsync(second, s =>
            s.GetRequiredService<PeerDirectory>().PinAsync(Address, fetched.Document!, default))).Peer!;
        api.Address.Should().Be(Address);

        var secondDocument = (await InScopeAsync(second, s => s.GetRequiredService<PeerIdentity>().GetDocumentAsync(default)))!;
        var token = await InScopeAsync(Fixture.Services, async s =>
        {
            var peer = (await s.GetRequiredService<PeerDirectory>().PinAsync("https://second.example", secondDocument, default)).Peer!;
            return await s.GetRequiredService<PeerRequestSigner>().CreateTokenAsync(peer, "POST", "/api/v4/peer/people", body, default);
        });

        Task<PeerRequestVerification> VerifyAsync(byte[] received) => InScopeAsync(second, s =>
            s.GetRequiredService<PeerRequestVerifier>()
                .VerifyAsync(new PeerInboundRequest(token, "POST", "/api/v4/peer/people", received), default));

        (await VerifyAsync("{\"people\":[7]}"u8.ToArray())).Refusal.Should().Be(PeerRequestRefusal.RequestMismatch);
        (await VerifyAsync(body)).Peer.Should().BeEquivalentTo(api);
        (await VerifyAsync(body)).Refusal.Should().Be(PeerRequestRefusal.Replayed);

        using var admin = InstanceKeyClient();
        var peers = await admin.GetFromJsonAsync<JsonElement>(AdminRoute);
        var listed = peers.EnumerateArray().Should().ContainSingle().Subject;
        listed.GetProperty("address").GetString().Should().Be("https://second.example");
        listed.GetProperty("status").GetString().Should().Be("active");
        listed.GetProperty("keyIds").EnumerateArray().Select(k => k.GetString()).Should().Equal(secondDocument.Keys.Select(k => k.Kid));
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
            services.AddDataProtection().SetApplicationName("Nocturne").PersistKeysToNocturneDb();
            services.AddTransient<IPlatformPolicyRepository, PlatformPolicyRepository>();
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
