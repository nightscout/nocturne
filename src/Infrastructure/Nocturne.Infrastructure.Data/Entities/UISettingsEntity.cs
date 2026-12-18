using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A tenant's UI settings: one JSON column per section of
/// <see cref="Nocturne.Core.Models.Configuration.UISettingsSections"/>, plus the alarm configuration,
/// which the notifications section serves but this row keeps apart. A null column is a section the
/// tenant never saved. One row per tenant.
/// </summary>
[Table("ui_settings")]
public class UISettingsEntity : ITenantScoped, ISystemTimestamped, IAuditable
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [AuditRedacted]
    [Column("devices", TypeName = "jsonb")]
    public string? Devices { get; set; }

    [AuditRedacted]
    [Column("algorithm", TypeName = "jsonb")]
    public string? Algorithm { get; set; }

    [AuditRedacted]
    [Column("features", TypeName = "jsonb")]
    public string? Features { get; set; }

    /// <summary>The notifications section without its alarm configuration.</summary>
    [AuditRedacted]
    [Column("notifications", TypeName = "jsonb")]
    public string? Notifications { get; set; }

    [AuditRedacted]
    [Column("services", TypeName = "jsonb")]
    public string? Services { get; set; }

    [AuditRedacted]
    [Column("data_quality", TypeName = "jsonb")]
    public string? DataQuality { get; set; }

    /// <summary>The alarm profiles, custom sounds and emergency contacts.</summary>
    [AuditRedacted]
    [Column("alarm_configuration", TypeName = "jsonb")]
    public string? AlarmConfiguration { get; set; }

    /// <summary>
    /// The tracker step a write that turned sensor change detection on still owes, or null when none
    /// is owed (<see cref="Nocturne.Core.Contracts.Profiles.IUISettingsService.GetPendingSensorDetectionStepAsync"/>).
    /// </summary>
    [AuditIgnored]
    [Column("sensor_detection_step_pending")]
    public Guid? SensorDetectionStepPending { get; set; }

    [AuditIgnored]
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [AuditIgnored]
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }
}
