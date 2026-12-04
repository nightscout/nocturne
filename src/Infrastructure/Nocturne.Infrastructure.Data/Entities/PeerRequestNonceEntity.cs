using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// The id of a signed request a peer has already used. In the database, not in memory, so a
/// request one API process accepted is refused by every other.
/// </summary>
[Table("peer_request_nonces")]
public class PeerRequestNonceEntity
{
    [Column("peer_id")]
    public Guid PeerId { get; set; }

    [Required]
    [MaxLength(64)]
    [Column("request_id")]
    public string RequestId { get; set; } = string.Empty;

    /// <summary>When the request itself stops being accepted. The row is pruned some time after.</summary>
    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }
}
