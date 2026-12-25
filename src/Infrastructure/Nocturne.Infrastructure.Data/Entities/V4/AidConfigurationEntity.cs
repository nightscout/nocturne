using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>One <see cref="AidConfigurationPeriod"/>. Derived from uploads, so it is not audited.</summary>
/// <remarks>A row ends where the next one starts, so the rows of a tenant leave no gap and never overlap.</remarks>
[Table("aid_configurations")]
public class AidConfigurationEntity : ITenantScoped, ISystemTimestamped
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("start_timestamp")]
    public DateTime StartTimestamp { get; set; }

    [Column("last_seen_at")]
    public DateTime LastSeenAt { get; set; }

    [Column("end_timestamp")]
    public DateTime? EndTimestamp { get; set; }

    [Column("source")]
    [MaxLength(ColumnLengths.AidConfiguration.Source)]
    public AidConfigurationSource Source { get; set; }

    [Column("app")]
    [MaxLength(RecordColumnLengths.Provenance)]
    public string? App { get; set; }

    [Column("version")]
    [MaxLength(ColumnLengths.AidConfiguration.Name)]
    public string? Version { get; set; }

    [Column("aps_plugin")]
    [MaxLength(ColumnLengths.AidConfiguration.Name)]
    public string? ApsPlugin { get; set; }

    [Column("sensitivity_plugin")]
    [MaxLength(ColumnLengths.AidConfiguration.Name)]
    public string? SensitivityPlugin { get; set; }

    [Column("insulin_plugin")]
    [MaxLength(ColumnLengths.AidConfiguration.Name)]
    public string? InsulinPlugin { get; set; }

    [Column("smoothing_plugin")]
    [MaxLength(ColumnLengths.AidConfiguration.Name)]
    public string? SmoothingPlugin { get; set; }

    [Column("pump")]
    [MaxLength(ColumnLengths.AidConfiguration.Name)]
    public string? Pump { get; set; }

    [Column("settings", TypeName = "jsonb")]
    public string SettingsJson { get; set; } = "{}";

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }
}
