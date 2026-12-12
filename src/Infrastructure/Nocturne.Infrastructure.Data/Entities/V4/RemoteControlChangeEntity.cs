using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// When the tenant's <see cref="RemoteControlRegistrationEntity"/> rows last changed: one row per tenant, moved by
/// every write and delete of them.
/// </summary>
/// <remarks>
/// It outlives the registrations, so the profile document that served a deleted one is stamped modified at the
/// delete, and a follower revalidating it is not told the deleted token is current.
/// </remarks>
[Table("remote_control_changes")]
public class RemoteControlChangeEntity : ITenantScoped
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("changed_at")]
    public DateTime ChangedAt { get; set; }

    /// <summary>
    /// What the most recently written registrations served, newest first, as a JSON array of
    /// <see cref="Core.Models.V4.RemoteControlEcho"/>: hashes, which hold no token.
    /// </summary>
    [Column("served_echoes", TypeName = "jsonb")]
    public string? ServedEchoes { get; set; }
}
