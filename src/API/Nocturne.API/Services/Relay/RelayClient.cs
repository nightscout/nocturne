using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// What the relay answered: the value on success, else its status, its error code and, on a 429,
/// its <c>Retry-After</c>.
/// </summary>
public sealed record RelayResponse<T>(T? Value, HttpStatusCode Status, string? Error, TimeSpan? RetryAfter = null)
    where T : class
{
    public bool IsSuccess => Value is not null;
}

/// <summary>
/// The HTTP half of the relay protocol (<see cref="RelayProtocol"/>). Every request carries a proof
/// from the key it is made with; after connect it also carries the entitlement token.
/// </summary>
/// <remarks>
/// It uses its own named client (<see cref="HttpClientName"/>) and adds its headers per request, so
/// no other request this instance makes can pick them up: the free issue, translation and content
/// relays must stay anonymous.
/// </remarks>
public class RelayClient(IHttpClientFactory httpClients, IOptions<RelayOptions> options, TimeProvider time)
{
    public const string HttpClientName = "NocturneRelay";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static readonly MediaTypeHeaderValue Json = new("application/json");

    public Task<RelayResponse<RelayDeviceAuthorization>> StartDeviceAuthorizationAsync(
        RelayKey key, RelayDeviceAuthorizationRequest request, CancellationToken ct) =>
        SendAsync<RelayDeviceAuthorization>(HttpMethod.Post, RelayProtocol.DeviceAuthorizationPath, key, null, request, ct);

    public Task<RelayResponse<RelayTokenResponse>> PollTokenAsync(RelayKey key, string deviceCode, CancellationToken ct) =>
        SendAsync<RelayTokenResponse>(
            HttpMethod.Post, RelayProtocol.TokenPath, key, null, new RelayTokenRequest { DeviceCode = deviceCode }, ct);

    public Task<RelayResponse<RelayEntitlementResponse>> GetEntitlementAsync(RelayKey key, CancellationToken ct) =>
        SendAsync<RelayEntitlementResponse>(HttpMethod.Get, RelayProtocol.EntitlementPath, key, null, null, ct);

    /// <summary>Proof only at the relay; <paramref name="entitlementToken"/> goes along when there is a current one.</summary>
    public Task<RelayResponse<object>> DisconnectAsync(RelayKey key, string? entitlementToken, CancellationToken ct) =>
        SendAsync<object>(HttpMethod.Delete, RelayProtocol.InstancePath, key, entitlementToken, null, ct);

    /// <summary>Asks the relay for the Discord authorization address of a relayed sign-in with Discord (wire protocol v1.4 section 7).</summary>
    public Task<RelayResponse<RelayDiscordAuthorizeResponse>> AuthorizeDiscordAsync(
        RelayKey key, string entitlementToken, RelayDiscordAuthorizeRequest request, CancellationToken ct) =>
        SendAsync<RelayDiscordAuthorizeResponse>(HttpMethod.Post, RelayProtocol.DiscordAuthorizePath, key, entitlementToken, request, ct);

    /// <summary>The relay's entitlement signing keys (<see cref="RelayJose.ReadKeySet"/>).</summary>
    public async Task<IReadOnlyDictionary<string, RelayPublicJwk>> GetKeySetAsync(CancellationToken ct)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        using var response = await client.GetAsync(new Uri(options.Value.BaseUri, RelayProtocol.JwksPath), ct);
        response.EnsureSuccessStatusCode();
        return RelayJose.ReadKeySet(await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>The socket's address and the headers its handshake carries.</summary>
    public (Uri Uri, IReadOnlyDictionary<string, string> Headers) SocketHandshake(RelayKey key, string entitlementToken)
    {
        var https = new Uri(options.Value.BaseUri, RelayProtocol.SocketPath);
        var uri = new UriBuilder(https) { Scheme = https.Scheme == "http" ? "ws" : "wss", Port = https.IsDefaultPort ? -1 : https.Port }.Uri;
        return (uri, new Dictionary<string, string>
        {
            [RelayProtocol.ProofHeader] = RelayJose.CreateProof(key, "GET", uri, time.GetUtcNow(), entitlementToken),
            ["Authorization"] = $"{RelayProtocol.AuthorizationScheme} {entitlementToken}",
        });
    }

    private async Task<RelayResponse<T>> SendAsync<T>(
        HttpMethod method, string path, RelayKey key, string? entitlementToken, object? body, CancellationToken ct)
        where T : class
    {
        var uri = new Uri(options.Value.BaseUri, path);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Add(RelayProtocol.ProofHeader, RelayJose.CreateProof(key, method.Method, uri, time.GetUtcNow(), entitlementToken));
        if (entitlementToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue(RelayProtocol.AuthorizationScheme, entitlementToken);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), Json);

        using var client = httpClients.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, ct);

        if (response.IsSuccessStatusCode)
        {
            if (typeof(T) == typeof(object))
                return new RelayResponse<T>((T)new object(), response.StatusCode, null);

            try
            {
                var value = await response.Content.ReadFromJsonAsync<T>(RelayProtocol.Reading, ct);
                return new RelayResponse<T>(value, response.StatusCode, value is null ? "invalid_response" : null);
            }
            catch (JsonException)
            {
                return new RelayResponse<T>(null, response.StatusCode, "invalid_response");
            }
        }

        string? error = null;
        try
        {
            error = (await response.Content.ReadFromJsonAsync<RelayErrorResponse>(RelayProtocol.Reading, ct))?.Error;
        }
        catch (JsonException)
        {
        }
        catch (NotSupportedException)
        {
            // A body that is not JSON.
        }

        var retryAfter = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - time.GetUtcNow(),
            _ => (TimeSpan?)null,
        };
        return new RelayResponse<T>(null, response.StatusCode, error, retryAfter);
    }
}
