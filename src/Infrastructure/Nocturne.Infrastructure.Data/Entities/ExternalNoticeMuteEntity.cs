using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A sender outside Nocturne whose notices a member does not receive in one tenant. A sender with no
/// row is received. The sender is keyed as <see cref="ExternalNotificationEntity"/> keys it.
/// </summary>
[Table("external_notice_mutes")]
public class ExternalNoticeMuteEntity : ITenantScoped
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("subject_id")]
    public Guid SubjectId { get; set; }

    [Column("sender_kind")]
    [MaxLength(16)]
    public string SenderKind { get; set; } = string.Empty;

    [Column("sender_id")]
    [MaxLength(255)]
    public string SenderId { get; set; } = string.Empty;
}
