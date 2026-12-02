using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Peers;

/// <summary>
/// Which other Nocturne servers this one deals with. A peer is another server; the operator's block
/// list applies under every value.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeerPolicy>))]
public enum PeerPolicy
{
    /// <summary>Any server that is not blocked.</summary>
    [JsonStringEnumMemberName("open")] Open,

    /// <summary>Only the servers the operator listed.</summary>
    [JsonStringEnumMemberName("listed_only")] ListedOnly,

    /// <summary>No server. This one serves no identity document and refuses every peer.</summary>
    [JsonStringEnumMemberName("off")] Off,
}

/// <summary>What the operator said about one server's address.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeerAddressDisposition>))]
public enum PeerAddressDisposition
{
    /// <summary>Admitted under <see cref="PeerPolicy.ListedOnly"/>.</summary>
    [JsonStringEnumMemberName("listed")] Listed,

    /// <summary>Refused under every <see cref="PeerPolicy"/>.</summary>
    [JsonStringEnumMemberName("blocked")] Blocked,
}

/// <summary>How a server this one has met stands.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeerStatus>))]
public enum PeerStatus
{
    [JsonStringEnumMemberName("active")] Active,

    /// <summary>
    /// Suspended for what its <see cref="PeerSuspensionReason"/> says. It stays suspended until
    /// the operator accepts the keys it shows now.
    /// </summary>
    [JsonStringEnumMemberName("suspended")] Suspended,

    /// <summary>
    /// The operator blocked its address, one of its keys, in use or retired, or a key that
    /// announced one of them. A suspension underneath is kept.
    /// </summary>
    [JsonStringEnumMemberName("blocked")] Blocked,
}

/// <summary>Why a peer was suspended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeerSuspensionReason>))]
public enum PeerSuspensionReason
{
    /// <summary>Its identity document lists a key this server holds no row for and no key in use announced.</summary>
    [JsonStringEnumMemberName("key_changed")] KeyChanged,

    /// <summary>Its identity document names another address.</summary>
    [JsonStringEnumMemberName("address_changed")] AddressChanged,

    /// <summary>
    /// Its identity document lists a key this server holds for it as retired: one that was in use
    /// here until a document stopped listing it, one that the server's announcements say led to a
    /// key in use here, or one a key in use here announced and the server withdrew. No document
    /// listed the last two to this server. The server went back to an older key, or was restored
    /// from before it changed keys.
    /// </summary>
    [JsonStringEnumMemberName("retired_key_returned")] RetiredKeyReturned,

    /// <summary>
    /// Its identity document leads to more keys than this server holds for one peer, counted with
    /// the keys already held. The operator's reinstatement keeps only the keys accepted and the
    /// keys that led to them.
    /// </summary>
    [JsonStringEnumMemberName("key_limit_reached")] KeyLimitReached,

    /// <summary>
    /// The operator suspended it. It stands in place of the reason of a suspension the peer was
    /// under already.
    /// </summary>
    [JsonStringEnumMemberName("by_operator")] ByOperator,
}
