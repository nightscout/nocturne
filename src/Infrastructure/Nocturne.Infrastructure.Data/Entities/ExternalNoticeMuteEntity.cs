using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A sender outside Nocturne that a member muted in one tenant. A sender with no row is received. The kind is
/// that of <see cref="ExternalNotificationEntity"/>. The id is the operator's, the software id of a known app, or
/// the client id of another app.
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
    [MaxLength(ColumnLengths.ExternalNoticeMute.SenderId)]
    public string SenderId { get; set; } = string.Empty;
}
