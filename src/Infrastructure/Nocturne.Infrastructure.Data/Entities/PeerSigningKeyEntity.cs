using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A key this server signs with when it speaks to another server. Platform-level. Rows are never
/// deleted: a retired key's announcement still links the keys after it to the keys before it.
/// </summary>
[Table("peer_signing_keys")]
public class PeerSigningKeyEntity : ISystemCreated
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    /// <summary>
    /// The key's place in the order they were made, from 1. Unique, so replicas that make a key at
    /// the same moment keep one.
    /// </summary>
    [Column("sequence")]
    public int Sequence { get; set; }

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

    /// <summary>
    /// The PKCS#8 private key as a Data Protection payload. The Data Protection key ring is in the
    /// database and does not derive from the instance key, so a changed instance key still reads it.
    /// </summary>
    [Required]
    [Column("protected_private_key")]
    public byte[] ProtectedPrivateKey { get; set; } = [];

    /// <summary>
    /// The statement, signed by the key before this one, that this key is the server's. Null on the
    /// first key.
    /// </summary>
    [Column("announcement")]
    public string? Announcement { get; set; }

    [Column("retired_at")]
    public DateTime? RetiredAt { get; set; }

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }
}
