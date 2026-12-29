using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Services.Peers;

/// <summary>The one HTTP client this server reaches another Nocturne server with.</summary>
public static class PeerHttpClient
{
    public const string Name = "Peer";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>The longest answer read from a peer. An identity document is under a kilobyte.</summary>
    public const int MaxResponseBytes = 1024 * 1024;
}

public static class PeerServiceRegistration
{
    public static IServiceCollection AddPeers(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<PeerOptions>(configuration.GetSection(PeerOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);

        services.AddSingleton<PeerSigningKeyStore>();
        services.AddSingleton<PeerRequestNonces>();
        services.AddScoped<PeerIdentity>();
        services.AddScoped<PeerAddressRules>();
        services.AddScoped<PeerKeyBlocks>();
        services.AddScoped<PeerAdmission>();
        services.AddScoped<PeerDirectory>();
        services.AddScoped<PeerIdentityClient>();
        services.AddScoped<PeerRequestSigner>();
        services.AddScoped<PeerRequestVerifier>();

        // A peer's address is whatever a site owner typed or another server sent, so the socket is
        // pinned to an address that passed the policy. Redirects are off: a peer is its address,
        // and one that answers from elsewhere is not the server that was pinned.
        services.AddHttpClient(PeerHttpClient.Name, client =>
            {
                client.Timeout = PeerHttpClient.Timeout;
                client.MaxResponseContentBufferSize = PeerHttpClient.MaxResponseBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(provider => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectCallback = new PinnedConnector(
                    provider.GetRequiredService<IOptions<PeerOptions>>().Value.AllowPrivateAddresses
                        ? OutboundAddressPolicy.NotLinkLocal
                        : OutboundAddressPolicy.PubliclyRoutable).ConnectAsync,
            });

        return services;
    }
}
