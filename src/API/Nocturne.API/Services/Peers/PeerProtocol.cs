namespace Nocturne.API.Services.Peers;

/// <summary>
/// The fixed points of the protocol two Nocturne servers speak to each other. Two servers often run
/// different releases, so each states every version it speaks and a request names the one it uses.
/// </summary>
public static class PeerProtocol
{
    /// <summary>The versions this release speaks, oldest first.</summary>
    public static readonly IReadOnlyList<int> SupportedVersions = [1];

    /// <summary>
    /// Under <c>/.well-known/</c> because the deployment's gateway already routes that prefix to the
    /// API on every host, and RFC 8615 reserves it for a document about the origin.
    /// </summary>
    public const string IdentityDocumentPath = "/.well-known/nocturne-peer";

    /// <summary>
    /// A header of its own, not <c>Authorization</c>: the request authenticates a server, and the
    /// handlers that read <c>Authorization</c> authenticate a person or a client of one site.
    /// </summary>
    public const string RequestHeader = "Nocturne-Peer-Request";

    public const string RequestTokenType = "nocturne-peer-request+jwt";

    public const string KeyAnnouncementType = "nocturne-peer-key+jwt";

    /// <summary>How long a request this server signs is good for.</summary>
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromSeconds(60);

    /// <summary>The longest lifetime accepted from a peer, whatever it signed.</summary>
    public static readonly TimeSpan MaxRequestLifetime = TimeSpan.FromMinutes(5);

    /// <summary>How far two servers' clocks may disagree.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(60);

    /// <summary>The newest version both sides speak, or null when they share none.</summary>
    public static int? Negotiate(IEnumerable<int> theirs)
    {
        var common = theirs.Where(SupportedVersions.Contains).ToList();
        return common.Count == 0 ? null : common.Max();
    }
}
