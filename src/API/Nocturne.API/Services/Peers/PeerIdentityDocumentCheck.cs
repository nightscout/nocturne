using Nocturne.API.Models.Peers;

namespace Nocturne.API.Services.Peers;

public static class PeerIdentityDocumentCheck
{
    public const int MaxKeys = 16;

    private const int MaxProtocolVersions = 32;

    /// <summary>
    /// Whether <paramref name="document"/> is an identity document at all: an address, at least one
    /// protocol version, and between one and <see cref="MaxKeys"/> valid keys with different ids.
    /// Says nothing about whose it is.
    /// </summary>
    public static bool IsWellFormed(PeerIdentityDocument? document) =>
        document is
        {
            ProtocolVersions: { Count: > 0 and <= MaxProtocolVersions },
            Keys: { Count: > 0 and <= MaxKeys },
            KeyAnnouncements: not null,
        }
        && PeerAddress.TryNormalize(document.Address, out _)
        && document.Keys.All(PeerJws.IsValid)
        && document.Keys.Select(k => k.Kid).Distinct().Count() == document.Keys.Count;
}
