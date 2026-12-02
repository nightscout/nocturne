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
    /// Its address or its keys changed in a way no pinned key announced. It stays suspended until
    /// the operator accepts the keys it shows now.
    /// </summary>
    [JsonStringEnumMemberName("suspended")] Suspended,

    /// <summary>
    /// The operator blocked its address, one of its keys, or a key that announced one of its keys.
    /// A suspension underneath is kept.
    /// </summary>
    [JsonStringEnumMemberName("blocked")] Blocked,
}

/// <summary>Why a peer was suspended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeerSuspensionReason>))]
public enum PeerSuspensionReason
{
    /// <summary>Its identity document lists a key this server never pinned and no key in use announced.</summary>
    [JsonStringEnumMemberName("key_changed")] KeyChanged,

    /// <summary>Its identity document names another address.</summary>
    [JsonStringEnumMemberName("address_changed")] AddressChanged,

    /// <summary>
    /// Its identity document lists a key that was pinned here and has since been retired: the
    /// server went back to an older key, or was restored from before it changed keys.
    /// </summary>
    [JsonStringEnumMemberName("retired_key_returned")] RetiredKeyReturned,
}
