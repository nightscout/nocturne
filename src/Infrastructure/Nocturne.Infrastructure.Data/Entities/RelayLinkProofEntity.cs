using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A relay-signed proof naming a Discord user for this instance, kept until that user's link is
/// made here and the relay has added them to its directory, or until it expires (15 minutes).
/// Platform-level: a Discord user is linked to the instance, whichever sites they link to.
/// </summary>
[Table("relay_link_proofs")]
public class RelayLinkProofEntity
{
    /// <summary>The Discord user the proof names.</summary>
    [Key]
    [Column("platform_user_id")]
    [MaxLength(20)]
    public string PlatformUserId { get; set; } = string.Empty;

    /// <summary>The relay's signed claim (a compact JWS), sent back to it as is in <c>link.add</c>.</summary>
    [Column("proof")]
    [MaxLength(4096)]
    public string Proof { get; set; } = string.Empty;

    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
