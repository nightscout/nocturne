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

    /// <summary>The operator blocked the address.</summary>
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

    /// <summary>The identity document offered for the server is not one.</summary>
    InvalidDocument,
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

/// <summary>The operator's word on one server's address.</summary>
public sealed record PeerAddressRule(Guid Id, string Address, PeerAddressDisposition Disposition, DateTime CreatedAt);
