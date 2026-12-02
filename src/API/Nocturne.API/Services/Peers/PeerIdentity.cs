using Microsoft.Extensions.Options;
using Nocturne.API.Models.Peers;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Peers;

namespace Nocturne.API.Services.Peers;

/// <summary>This server as another server sees it.</summary>
public class PeerIdentity(
    IOptions<BaseDomainOptions> baseDomain, IPlatformPolicyRepository policies, PeerSigningKeyStore keys)
{
    /// <summary>
    /// This server's address, or null when it has none and so cannot deal with other servers.
    /// </summary>
    /// <remarks>
    /// From <see cref="BaseDomainOptions.PublicOrigin"/> alone. A request's host is whatever its
    /// sender wrote, forwarded headers included, and another server pins what this states.
    /// </remarks>
    public string? Address { get; } =
        PeerAddress.TryNormalize(baseDomain.Value.PublicOrigin, out var address) ? address : null;

    /// <summary>
    /// The identity document, or null when this server has no address, the operator turned
    /// <see cref="PeerPolicy.Off"/>, or it has no signing key in use.
    /// </summary>
    public async Task<PeerIdentityDocument?> GetDocumentAsync(CancellationToken ct)
    {
        if (Address is null || (await policies.GetAsync(ct)).PeerPolicy == PeerPolicy.Off)
            return null;

        var published = await keys.GetPublishedAsync(ct);
        if (published.Keys.Count == 0)
            return null;

        return new PeerIdentityDocument
        {
            Address = Address,
            ProtocolVersions = PeerProtocol.SupportedVersions,
            Keys = published.Keys,
            KeyAnnouncements = published.Announcements,
        };
    }
}
