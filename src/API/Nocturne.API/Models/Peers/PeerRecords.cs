using Nocturne.Core.Models.Peers;

namespace Nocturne.API.Models.Peers;

/// <summary>Another server this one may deal with now, as <c>PeerDirectory</c> found it.</summary>
/// <param name="Id">This server's own id for the peer.</param>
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

    /// <summary>
    /// The operator blocked the address, a key this server has in use for it, or a key that
    /// announced one of those, however far back, by the lineage this server stores; or, for a server
    /// that is not a peer, a key its identity document lists or one that announced such a key.
    /// </summary>
    Blocked,

    /// <summary>
    /// The peer's identity document lists a key the operator blocked, or a key a blocked key
    /// announced. Nothing of the document was applied: a refresh leaves the peer as it was, and a
    /// reinstatement leaves it suspended.
    /// </summary>
    DocumentBlocked,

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

    /// <summary>
    /// The peer's record changed while this was being decided, or while its document was being
    /// read, and nothing was applied. Look again.
    /// </summary>
    ChangedMeanwhile,

    /// <summary>
    /// The keys the server shows and the keys that led to them are more than this server keeps
    /// for one peer.
    /// </summary>
    TooManyKeys,
}

/// <summary>A peer, or why there is none. Exactly one of the two is set.</summary>
public sealed record PeerLookup(Peer? Peer, PeerRefusal? Refusal)
{
    public static PeerLookup Refused(PeerRefusal refusal) => new(null, refusal);
}

/// <summary>A server this one has linked with, for the operator.</summary>
/// <param name="Id">This server's own id for the peer, which the operator's requests name it by.</param>
/// <param name="Address">Its address, <c>https://host[:port]</c>.</param>
/// <param name="Status">Whether this server deals with it. A block shows before a suspension underneath it.</param>
/// <param name="FirstLinkedAt">When this server first linked with the peer.</param>
/// <param name="SuspendedAt">When it was suspended; null while it is not suspended.</param>
/// <param name="SuspensionReason">Why it was suspended; null while it is not suspended.</param>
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
/// <param name="Id">This server's own id for the peer, which a reinstatement names it by.</param>
/// <param name="Address">The address this server holds for the peer, <c>https://host[:port]</c>.</param>
/// <param name="StatedAddress">The address the document names, which is not the peer's when the two differ.</param>
/// <param name="KeyIds">The keys the document lists. Empty when it names another address.</param>
/// <param name="PinnedKeyIds">The pinned keys still in use.</param>
/// <param name="UnannouncedKeyIds">The listed keys this server holds no row for and that no key in use announced.</param>
/// <param name="RetiredKeyIds">The listed keys this server holds for the peer as retired.</param>
/// <param name="BlockedKeyIds">
/// The keys the operator's key blocks reach, among those this server holds for the peer, in use or
/// retired, and those the document lists: a key that is blocked itself, or that a blocked key
/// announced, however far back. The peer is refused while a key in use for it is blocked or
/// descends from a blocked key by the lineage this server stores. For a key with no stored parent,
/// a descent that only the peer's document states leaves the peer as it was and makes a refresh
/// answer <c>document_blocked</c>. The peer is not reinstated while a listed key is among these.
/// </param>
public sealed record PeerIdentityReview(
    Guid Id,
    string Address,
    string StatedAddress,
    IReadOnlyList<string> KeyIds,
    IReadOnlyList<string> PinnedKeyIds,
    IReadOnlyList<string> UnannouncedKeyIds,
    IReadOnlyList<string> RetiredKeyIds,
    IReadOnlyList<string> BlockedKeyIds);

/// <summary>A signing key the operator blocked, by its id.</summary>
public sealed record PeerKeyBlock(Guid Id, string KeyId, DateTime CreatedAt);

/// <summary>The operator's word on one server's address.</summary>
public sealed record PeerAddressRule(Guid Id, string Address, PeerAddressDisposition Disposition, DateTime CreatedAt);
