using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for patient insulin records (rapid-acting, long-acting, etc.)
/// Maps to Nocturne.Core.Models.V4.PatientInsulin
/// </summary>
[Table("patient_insulins")]
public class PatientInsulinEntity : ITenantScoped, IAuditable, ISoftDeletable, ISystemTimestamped, IIdentified
{
    /// <summary>
    /// The unique identifier of the tenant this record belongs to.
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>
    /// Primary key - UUID Version 7 for time-ordered, globally unique identification
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// Category of insulin stored as string (e.g. "RapidActing", "LongActing")
    /// </summary>
    [Column("insulin_category")]
    [MaxLength(32)]
    public string InsulinCategory { get; set; } = string.Empty;

    /// <summary>
    /// Insulin name (e.g. "Humalog", "Lantus")
    /// </summary>
    [Column("name")]
    [MaxLength(ColumnLengths.PatientInsulin.Name)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Date the insulin was started
    /// </summary>
    [Column("start_date")]
    public DateOnly? StartDate { get; set; }

    /// <summary>
    /// Date the insulin was stopped
    /// </summary>
    [Column("end_date")]
    public DateOnly? EndDate { get; set; }

    /// <summary>
    /// Whether this insulin is currently in use
    /// </summary>
    [Column("is_current")]
    public bool IsCurrent { get; set; }

    /// <summary>
    /// Free-text notes about the insulin
    /// </summary>
    [Column("notes")]
    [MaxLength(ColumnLengths.PatientInsulin.Notes)]
    public string? Notes { get; set; }

    /// <summary>
    /// Reference to a specific insulin formulation definition
    /// </summary>
    [Column("formulation_id")]
    [MaxLength(ColumnLengths.PatientInsulin.FormulationId)]
    public string? FormulationId { get; set; }

    /// <summary>
    /// Whether this is the person's own insulin, not a catalogue one; name matching skips it
    /// </summary>
    [Column("is_own_insulin")]
    public bool IsOwnInsulin { get; set; }

    /// <summary>
    /// Duration of insulin action in hours
    /// </summary>
    [Column("dia")]
    public double Dia { get; set; }

    /// <summary>
    /// Peak activity time in minutes
    /// </summary>
    [Column("peak")]
    public int Peak { get; set; }

    /// <summary>
    /// Insulin activity curve type (e.g. "rapid-acting", "ultra-rapid")
    /// </summary>
    [Column("curve")]
    [MaxLength(ColumnLengths.PatientInsulin.Curve)]
    public string Curve { get; set; } = "rapid-acting";

    /// <summary>
    /// Insulin concentration in units/mL (e.g. 100 for U-100); null when nobody set it
    /// </summary>
    [Column("concentration")]
    public int? Concentration { get; set; }

    /// <summary>
    /// Role of the insulin: Bolus, Basal, or Both
    /// </summary>
    [Column("role")]
    [MaxLength(16)]
    public string Role { get; set; } = "Both";

    /// <summary>
    /// Whether this is the primary insulin for its role
    /// </summary>
    [Column("is_primary")]
    public bool IsPrimary { get; set; }

    /// <summary>
    /// System tracking: when record was inserted
    /// </summary>
    [AuditIgnored]
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// System tracking: when record was last updated
    /// </summary>
    [AuditIgnored]
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Soft-delete timestamp. When non-null the record is treated as deleted
    /// by the global query filter and is invisible above the repository layer.
    /// </summary>
    [AuditIgnored]
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}
