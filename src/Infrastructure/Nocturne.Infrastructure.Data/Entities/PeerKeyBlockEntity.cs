using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A signing key the operator blocked. Platform-level. A block on an address stops at the address:
/// the same server under another host name or port passes it, and its key does not change with its
/// name.
/// </summary>
[Table("peer_key_blocks")]
public class PeerKeyBlockEntity : ISystemCreated
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    /// <inheritdoc cref="PeerKeyEntity.KeyId"/>
    [Required]
    [MaxLength(64)]
    [Column("key_id")]
    public string KeyId { get; set; } = string.Empty;

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }
}
