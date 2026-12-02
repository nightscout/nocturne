using Nocturne.Core.Models.Peers;

namespace Nocturne.API.Models.Peers;

/// <summary>Another server this one may deal with now, as <c>PeerDirectory</c> found it.</summary>
/// <param name="Address">Its address, <c>https://host[:port]</c>.</param>
/// <param name="ProtocolVersion">The newest version of the protocol between servers both sides speak.</param>
/// <param name="Keys">The pinned keys that verify what it signs.</param>
public sealed record Peer(Guid Id, string Address, int ProtocolVersion, IReadOnlyList<PeerJwk> Keys);

/// <summary>Why this server will not deal with another.</summary>
public enum PeerRefusal
{
    /// <summary>This server has no address of its own, so it cannot deal with any server.</summary>
    Unavailable,

    /// <summary>The operator turned dealing with other servers off.</summary>
    PolicyOff,

    /// <summary>The operator blocked the address, or a key the server shows or is pinned to.</summary>
    Blocked,

    /// <summary>Only listed servers are admitted and the address is not listed.</summary>
    NotListed,

    /// <summary>Not a server address.</summary>
    InvalidAddress,

    /// <summary>The address is this server's own.</summary>
    Self,

    /// <summary>No site owner has approved a link with the server.</summary>
    Unknown,

    Suspended,

    /// <summary>The two servers share no version of the protocol between them.</summary>
    IncompatibleProtocol,

    /// <summary>What the server serves as its identity document is not one, or names another server.</summary>
    InvalidDocument,

    /// <summary>The server did not answer, or is at an address this server may not reach.</summary>
    Unreachable,

    /// <summary>The server answered that it has no identity document.</summary>
    NoDocument,

    /// <summary>The server's identity document is not the one the operator accepted.</summary>
    DocumentChanged,

    /// <summary>There is no suspension to lift.</summary>
    NotSuspended,
}

/// <summary>A peer, or why there is none. Exactly one of the two is set.</summary>
public sealed record PeerLookup(Peer? Peer, PeerRefusal? Refusal)
{
    public static PeerLookup Refused(PeerRefusal refusal) => new(null, refusal);
}

/// <summary>A server this one has linked with, for the operator.</summary>
/// <param name="KeyIds">The ids of the pinned keys still in use.</param>
public sealed record PeerSummary(
    Guid Id,
    string Address,
    PeerStatus Status,
    DateTime FirstLinkedAt,
    DateTime? SuspendedAt,
    PeerSuspensionReason? SuspensionReason,
    IReadOnlyList<string> KeyIds);

/// <summary>
/// What a peer's identity document shows now, beside what is pinned for it, for an operator who
/// decides whether to lift its suspension.
/// </summary>
/// <param name="StatedAddress">The address the document names, which is not the peer's when the two differ.</param>
/// <param name="KeyIds">The keys the document lists. Empty when it names another address.</param>
/// <param name="PinnedKeyIds">The pinned keys still in use.</param>
/// <param name="UnannouncedKeyIds">The listed keys that are not pinned and that no pinned key announced.</param>
public sealed record PeerIdentityReview(
    Guid Id,
    string Address,
    string StatedAddress,
    IReadOnlyList<string> KeyIds,
    IReadOnlyList<string> PinnedKeyIds,
    IReadOnlyList<string> UnannouncedKeyIds);

/// <summary>A signing key the operator blocked, by its id.</summary>
public sealed record PeerKeyBlock(Guid Id, string KeyId, DateTime CreatedAt);

/// <summary>The operator's word on one server's address.</summary>
public sealed record PeerAddressRule(Guid Id, string Address, PeerAddressDisposition Disposition, DateTime CreatedAt);
