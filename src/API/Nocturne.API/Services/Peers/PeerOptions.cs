namespace Nocturne.API.Services.Peers;

/// <summary>Deployment settings for speaking to other Nocturne servers, from the <c>Peers</c> section.</summary>
public sealed class PeerOptions
{
    public const string SectionName = "Peers";

    /// <summary>
    /// Whether this server may reach a peer on a private or loopback address
    /// (<c>Peers__AllowPrivateAddresses=true</c>). Off, every peer must be publicly routable. For
    /// two servers on one LAN or one Docker network; link-local addresses stay refused either way.
    /// </summary>
    /// <remarks>
    /// Configuration and not a platform setting: it describes the network the deployment sits on,
    /// and whoever can sign in as a platform admin must not be able to point the server at it.
    /// </remarks>
    public bool AllowPrivateAddresses { get; set; }
}
