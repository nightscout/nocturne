using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.Peers;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Another Nocturne server a site owner here approved a link with. Platform-level: the server is
/// the same server for every site that links to it.
/// </summary>
[Table("peers")]
public class PeerEntity : ISystemTimestamped
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    /// <summary>The server's origin in its normal form, <c>https://host[:port]</c>.</summary>
    [Required]
    [MaxLength(255)]
    [Column("address")]
    public string Address { get; set; } = string.Empty;

    [Column("first_linked_at")]
    public DateTime FirstLinkedAt { get; set; }

    /// <summary>The versions of the protocol between servers its identity document last stated.</summary>
    [Column("protocol_versions")]
    public int[] ProtocolVersions { get; set; } = [];

    /// <summary>Null while the peer is not suspended.</summary>
    [Column("suspended_at")]
    public DateTime? SuspendedAt { get; set; }

    [MaxLength(32)]
    [Column("suspension_reason")]
    public PeerSuspensionReason? SuspensionReason { get; set; }

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }

    public List<PeerKeyEntity> Keys { get; set; } = [];
}

/// <summary>
/// A public key held for a peer: one pinned and in use, or one held retired because it was in use
/// once, because the peer's announcements say it led to a key that was, or because a key in use
/// announced it and the peer never listed it.
/// </summary>
[Table("peer_keys")]
public class PeerKeyEntity : ISystemCreated
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("peer_id")]
    public Guid PeerId { get; set; }

    public PeerEntity? Peer { get; set; }

    /// <summary>The RFC 7638 thumbprint of <see cref="PublicJwk"/>.</summary>
    [Required]
    [MaxLength(64)]
    [Column("key_id")]
    public string KeyId { get; set; } = string.Empty;

    [Required]
    [MaxLength(16)]
    [Column("algorithm")]
    public string Algorithm { get; set; } = string.Empty;

    [Required]
    [Column("public_jwk")]
    public string PublicJwk { get; set; } = string.Empty;

    [Column("pinned_at")]
    public DateTime PinnedAt { get; set; }

    /// <summary>
    /// The key that announced this one, or null when none is known to have: the pinned key whose
    /// announcement admitted it, or the key the peer's identity document said announced it when an
    /// owner or the operator accepted that document. Read only to judge the operator's key blocks,
    /// never to trust a key.
    /// </summary>
    [MaxLength(64)]
    [Column("announced_under_key_id")]
    public string? AnnouncedUnderKeyId { get; set; }

    /// <summary>
    /// When the peer's identity document was first seen without the key among those it lists. A
    /// retired key verifies nothing.
    /// </summary>
    [Column("retired_at")]
    public DateTime? RetiredAt { get; set; }

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }
}
