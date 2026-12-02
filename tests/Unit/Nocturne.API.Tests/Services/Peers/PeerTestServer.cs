using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers;
using Nocturne.API.Models.Peers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Peers;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Peers;

/// <summary>
/// The wire between <see cref="PeerTestServer"/>s: an <see cref="IHttpClientFactory"/> whose clients
/// reach a server by its address and get what its identity controller answers.
/// </summary>
internal sealed class PeerTestNetwork : IHttpClientFactory
{
    private readonly Dictionary<string, Func<HttpRequestMessage, Task<HttpResponseMessage>>> _hosts = [];

    /// <summary>The client name asked for on every call that reached the wire.</summary>
    public List<string> ClientNames { get; } = [];

    public List<Uri> Requests { get; } = [];

    public void Serve(string address, Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) =>
        _hosts[address] = answer;

    public void Serve(string address, HttpStatusCode status, string body) =>
        Serve(address, _ => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }));

    public void Disconnect(string address) => _hosts.Remove(address);

    public HttpClient CreateClient(string name)
    {
        ClientNames.Add(name);
        return new HttpClient(new Wire(this));
    }

    private sealed class Wire(PeerTestNetwork network) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            network.Requests.Add(request.RequestUri!);
            return network._hosts.TryGetValue(request.RequestUri!.GetLeftPart(UriPartial.Authority), out var answer)
                ? answer(request)
                : throw new HttpRequestException($"Nothing answers at {request.RequestUri.Host}.");
        }
    }
}

/// <summary>
/// One Nocturne server's peer services over a database of its own, registered as the API registers
/// them, with the Data Protection key ring in that database. Building a second one over the same
/// database is that server restarted, or another replica of it.
/// </summary>
internal sealed class PeerTestServer : IAsyncDisposable
{
    public const string FirstInstanceKey = "the-instance-key-this-server-started-with";

    private readonly ServiceProvider _provider;

    public PeerTestServer(
        TestDatabase database,
        string host,
        PeerTestNetwork network,
        FakeTimeProvider clock,
        string instanceKey = FirstInstanceKey)
    {
        Address = host.Length == 0 ? string.Empty : $"https://{host}";
        Clock = clock;

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ServiceNames.ConfigKeys.InstanceKey] = instanceKey })
            .Build();

        _provider = TestContexts.BuildProvider(database.AppConnectionString, configure: services =>
        {
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<ISecretEncryptionService, SecretEncryptionService>();
            services.AddSingleton<InstanceKeyCheck>();
            services.AddDataProtection().SetApplicationName("Nocturne").PersistKeysToNocturneDb();
            services.AddTransient<IPlatformPolicyRepository, PlatformPolicyRepository>();
            services.AddSingleton<TimeProvider>(clock);
            services.Configure<BaseDomainOptions>(options => options.BaseDomain = host);
            services.AddPeers(configuration);
            services.AddSingleton<IHttpClientFactory>(network);
        });

        if (Address.Length > 0)
            network.Serve(Address, AnswerAsync);
    }

    public string Address { get; }

    public FakeTimeProvider Clock { get; }

    public IServiceProvider Services => _provider;

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public Task<PeerIdentityDocument?> DocumentAsync() =>
        InScopeAsync(s => s.GetRequiredService<PeerIdentity>().GetDocumentAsync(default));

    public Task<PeerIdentityFetch> FetchAsync(string address) =>
        InScopeAsync(s => s.GetRequiredService<PeerIdentityClient>().FetchAsync(address, default));

    public Task<PeerRefusal?> JudgeAsync(string address) =>
        InScopeAsync(s => s.GetRequiredService<PeerDirectory>().JudgeAsync(address, default));

    public Task<PeerLookup> FindAsync(string address) =>
        InScopeAsync(s => s.GetRequiredService<PeerDirectory>().FindAsync(address, default));

    public Task<PeerLookup> PinAsync(string address, PeerIdentityDocument document) =>
        InScopeAsync(s => s.GetRequiredService<PeerDirectory>().PinAsync(address, document, default));

    public Task<PeerLookup> ReconcileAsync(string address, PeerIdentityDocument document) =>
        InScopeAsync(s => s.GetRequiredService<PeerDirectory>().ReconcileAsync(address, document, default));

    public Task<IReadOnlyList<PeerSummary>> ListAsync() =>
        InScopeAsync(s => s.GetRequiredService<PeerDirectory>().ListAsync(default));

    public Task<PeerAddressRule?> RuleAsync(string address, PeerAddressDisposition disposition) =>
        InScopeAsync(s => s.GetRequiredService<PeerAddressRules>().SetAsync(address, disposition, default));

    public Task<PlatformPolicy> SetPolicyAsync(PeerPolicy policy) =>
        InScopeAsync(s => s.GetRequiredService<IPlatformPolicyRepository>()
            .UpdateAsync(new PlatformPolicyUpdate(PeerPolicy: policy), default));

    public Task<string> SignAsync(Peer peer, string method, string pathAndQuery, byte[] body) =>
        InScopeAsync(s => s.GetRequiredService<PeerRequestSigner>()
            .CreateTokenAsync(peer, method, pathAndQuery, body, default));

    public Task<PeerRequestVerification> VerifyAsync(string? token, string method, string pathAndQuery, byte[] body) =>
        InScopeAsync(s => s.GetRequiredService<PeerRequestVerifier>()
            .VerifyAsync(new PeerInboundRequest(token, method, pathAndQuery, body), default));

    /// <summary>Reads the other server's document and pins it, as an owner's approval of a link will.</summary>
    public async Task<Peer> LinkToAsync(PeerTestServer other)
    {
        var fetched = await FetchAsync(other.Address);
        var pinned = await PinAsync(other.Address, fetched.Document!);
        return pinned.Peer ?? throw new InvalidOperationException($"{Address} refused {other.Address}: {pinned.Refusal}");
    }

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri!.AbsolutePath != PeerProtocol.IdentityDocumentPath)
            return new HttpResponseMessage(HttpStatusCode.NotFound);

        var result = await InScopeAsync(s =>
            new PeerIdentityController(s.GetRequiredService<PeerIdentity>()).GetIdentity(default));
        return result.Result is OkObjectResult { Value: PeerIdentityDocument document }
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(document), Encoding.UTF8, "application/json"),
            }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}
