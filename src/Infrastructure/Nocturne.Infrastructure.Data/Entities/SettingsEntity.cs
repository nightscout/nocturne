using Nocturne.Core.Constants;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// PostgreSQL entity for Settings entries
/// Maps to Nocturne.Core.Models.Settings
/// </summary>
[Table("settings")]
public class SettingsEntity : ITenantScoped, IAuditable, ISystemTimestamped, ISoftDeletable, IOriginalIdentified
{
    /// <summary>
    /// Identifier of the tenant this setting belongs to
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>Row id, unique within its tenant: the primary key is <c>(TenantId, Id)</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Original MongoDB ObjectId as string for reference/migration tracking
    /// </summary>
    [Column("original_id")]
    [MaxLength(24)]
    public string? OriginalId { get; set; }

    /// <summary>
    /// The setting key/name
    /// </summary>
    [Column("key")]
    [Required]
    [MaxLength(ColumnLengths.Settings.Key)]
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// The setting value as JSON string (can be any JSON value)
    /// </summary>
    [AuditRedacted]
    [Column("value")]
    public string? Value { get; set; }

    /// <summary>
    /// ISO 8601 formatted creation timestamp
    /// </summary>
    [Column("created_at")]
    [MaxLength(ColumnLengths.Settings.CreatedAt)]
    public string? CreatedAt { get; set; }

    /// <summary>
    /// Timestamp in milliseconds since Unix epoch
    /// </summary>
    [Column("mills")]
    public long Mills { get; set; }

    /// <summary>
    /// UTC offset in minutes
    /// </summary>
    [Column("utc_offset")]
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Server timestamp when the setting was created (Unix timestamp in milliseconds)
    /// </summary>
    [Column("srv_created")]
    public DateTimeOffset? SrvCreated { get; set; }

    /// <summary>
    /// Optional app field indicating which application created/modified this setting
    /// </summary>
    [Column("app")]
    [MaxLength(ColumnLengths.Settings.Provenance)]
    [FitToColumn]
    public string? App { get; set; }

    /// <summary>
    /// Optional device field indicating which device created/modified this setting
    /// </summary>
    [Column("device")]
    [MaxLength(ColumnLengths.Settings.Provenance)]
    [FitToColumn]
    public string? Device { get; set; }

    /// <summary>
    /// User that created or last modified this setting
    /// </summary>
    [Column("entered_by")]
    [MaxLength(ColumnLengths.Settings.Provenance)]
    [FitToColumn]
    public string? EnteredBy { get; set; }

    /// <summary>
    /// Version or revision number for this setting
    /// </summary>
    [Column("version")]
    public int? Version { get; set; }

    /// <summary>
    /// Whether this setting is currently active/enabled
    /// </summary>
    [Column("is_active")]
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Optional notes or description for this setting
    /// </summary>
    [Column("notes")]
    [MaxLength(1000)]
    [FitToColumn]
    public string? Notes { get; set; }

    /// <summary>
    /// System-generated creation timestamp for audit tracking
    /// </summary>
    [AuditIgnored]
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    /// <summary>
    /// System-generated update timestamp for audit tracking
    /// </summary>
    [AuditIgnored]
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }

    /// <summary>
    /// When the setting was deleted. The row is kept, as Nightscout keeps a deleted v3 document, so the
    /// v3 settings history can tell a syncing client of the delete.
    /// </summary>
    [AuditIgnored]
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }

    /// <summary>
    /// Additional properties from import (stored as JSON)
    /// </summary>
    [AuditRedacted]
    [Column("additional_properties", TypeName = "jsonb")]
    public string? AdditionalPropertiesJson { get; set; }
}
