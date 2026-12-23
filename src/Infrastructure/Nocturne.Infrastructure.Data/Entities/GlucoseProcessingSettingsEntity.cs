using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A tenant's <see cref="Nocturne.Core.Models.V4.GlucoseProcessingSettings"/>. One row per tenant, written the first
/// time it saves one of them.
/// </summary>
[Table("glucose_processing_settings")]
public class GlucoseProcessingSettingsEntity : ITenantScoped, ISystemTimestamped, IAuditable
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>The name of a <see cref="Nocturne.Core.Models.V4.GlucoseProcessing"/>, or null for no preference.</summary>
    [Column("preferred_processing")]
    [MaxLength(20)]
    public string? PreferredProcessing { get; set; }

    /// <summary>The <see cref="Nocturne.Core.Models.V4.GlucoseProcessingSourceDefault"/> list.</summary>
    [Column("source_defaults", TypeName = "jsonb")]
    public string SourceDefaults { get; set; } = "[]";

    [AuditIgnored]
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [AuditIgnored]
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }
}
