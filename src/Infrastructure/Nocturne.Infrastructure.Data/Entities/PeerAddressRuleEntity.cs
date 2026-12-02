using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.Peers;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// The operator's word on one server's address: listed or blocked. Platform-level, and apart from
/// <see cref="PeerEntity"/> because the operator can name a server this one has never met, and
/// lifting a block must leave a peer's own state as it was.
/// </summary>
[Table("peer_address_rules")]
public class PeerAddressRuleEntity : ISystemTimestamped
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    /// <inheritdoc cref="PeerEntity.Address"/>
    [Required]
    [MaxLength(255)]
    [Column("address")]
    public string Address { get; set; } = string.Empty;

    [MaxLength(16)]
    [Column("disposition")]
    public PeerAddressDisposition Disposition { get; set; }

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }
}
