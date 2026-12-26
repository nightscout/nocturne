using System.Runtime.Serialization;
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
    [EnumMember(Value = "open"), JsonStringEnumMemberName("open")] Open,

    /// <summary>Only the servers the operator listed.</summary>
    [EnumMember(Value = "listed_only"), JsonStringEnumMemberName("listed_only")] ListedOnly,

    /// <summary>No server. This one serves no identity document and refuses every peer.</summary>
    [EnumMember(Value = "off"), JsonStringEnumMemberName("off")] Off,
}

/// <summary>What the operator said about one server's address.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeerAddressDisposition>))]
public enum PeerAddressDisposition
{
    /// <summary>Admitted under <see cref="PeerPolicy.ListedOnly"/>.</summary>
    [EnumMember(Value = "listed"), JsonStringEnumMemberName("listed")] Listed,

    /// <summary>Refused under every <see cref="PeerPolicy"/>.</summary>
    [EnumMember(Value = "blocked"), JsonStringEnumMemberName("blocked")] Blocked,
}

/// <summary>How a server this one has met stands.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeerStatus>))]
public enum PeerStatus
{
    [EnumMember(Value = "active"), JsonStringEnumMemberName("active")] Active,

    /// <summary>
    /// Suspended for what its <see cref="PeerSuspensionReason"/> says. It stays suspended until
    /// the operator accepts the keys it shows now.
    /// </summary>
    [EnumMember(Value = "suspended"), JsonStringEnumMemberName("suspended")] Suspended,

    /// <summary>
    /// The operator blocked its address, one of its keys in use, or a key that announced one of
    /// them, however far back, by the lineage this server stores. A suspension underneath is kept.
    /// </summary>
    [EnumMember(Value = "blocked"), JsonStringEnumMemberName("blocked")] Blocked,
}

/// <summary>Why a peer was suspended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeerSuspensionReason>))]
public enum PeerSuspensionReason
{
    /// <summary>Its identity document lists a key this server holds no row for and no key in use announced.</summary>
    [EnumMember(Value = "key_changed"), JsonStringEnumMemberName("key_changed")] KeyChanged,

    /// <summary>Its identity document names another address.</summary>
    [EnumMember(Value = "address_changed"), JsonStringEnumMemberName("address_changed")] AddressChanged,

    /// <summary>
    /// Its identity document lists a key this server holds for it as retired: one that was in use
    /// here until a document stopped listing it, one that the server's announcements say led to a
    /// key in use here, or one a key in use here announced and the server withdrew. No document
    /// listed the last two to this server. The server went back to an older key, or was restored
    /// from before it changed keys.
    /// </summary>
    [EnumMember(Value = "retired_key_returned"), JsonStringEnumMemberName("retired_key_returned")] RetiredKeyReturned,

    /// <summary>
    /// Its identity document leads to more keys than this server holds for one peer, counted with
    /// the keys already held. The operator's reinstatement keeps only the keys accepted and the
    /// keys that led to them.
    /// </summary>
    [EnumMember(Value = "key_limit_reached"), JsonStringEnumMemberName("key_limit_reached")] KeyLimitReached,

    /// <summary>The operator suspended it when it was not suspended.</summary>
    [EnumMember(Value = "by_operator"), JsonStringEnumMemberName("by_operator")] ByOperator,
}
