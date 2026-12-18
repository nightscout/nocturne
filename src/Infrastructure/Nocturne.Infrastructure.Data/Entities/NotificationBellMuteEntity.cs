using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A notification type a member turned off in their bell in one tenant. A type with no row shows.
/// </summary>
[Table("notification_bell_mutes")]
public class NotificationBellMuteEntity : ITenantScoped
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("subject_id")]
    public Guid SubjectId { get; set; }

    /// <summary>The wire type, as <c>in_app_notifications.type</c> holds it.</summary>
    [Column("notification_type")]
    [MaxLength(ColumnLengths.InAppNotification.Type)]
    public string NotificationType { get; set; } = string.Empty;
}
