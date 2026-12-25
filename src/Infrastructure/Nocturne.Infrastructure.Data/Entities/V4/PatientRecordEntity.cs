using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for patient record data (diabetes type, diagnosis, demographics)
/// Maps to Nocturne.Core.Models.V4.PatientRecord
/// </summary>
/// <remarks>
/// A person who may read the audit log learns nothing personal from it: every field about the person is
/// <see cref="AuditRedactedAttribute"/>, <see cref="TargetGroup"/> too, which can say that they are pregnant or older.
/// </remarks>
[Table("patient_records")]
public class PatientRecordEntity : ITenantScoped, IAuditable, ISoftDeletable, ISystemTimestamped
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
    /// Type of diabetes stored as string (e.g. "Type1", "Type2", "LADA")
    /// </summary>
    [AuditRedacted]
    [Column("diabetes_type")]
    [MaxLength(32)]
    public string? DiabetesType { get; set; }

    /// <summary>
    /// Free-text description when DiabetesType is "Other"
    /// </summary>
    [AuditRedacted]
    [Column("diabetes_type_other")]
    [MaxLength(ColumnLengths.PatientRecord.DiabetesTypeOther)]
    public string? DiabetesTypeOther { get; set; }

    /// <summary>
    /// Date of diabetes diagnosis
    /// </summary>
    [AuditRedacted]
    [Column("diagnosis_date")]
    public DateOnly? DiagnosisDate { get; set; }

    /// <summary>
    /// Patient date of birth
    /// </summary>
    [AuditRedacted]
    [Column("date_of_birth")]
    public DateOnly? DateOfBirth { get; set; }

    /// <summary>
    /// Patient biological (natal) sex stored as string (e.g. "Female", "Male"). Optional.
    /// Distinct from pronouns/gender; used for sex-specific normative reference ranges.
    /// </summary>
    [AuditRedacted]
    [Column("sex")]
    [MaxLength(16)]
    public string? Sex { get; set; }

    /// <summary>
    /// Patient preferred name
    /// </summary>
    [AuditRedacted]
    [Column("preferred_name")]
    [MaxLength(ColumnLengths.PatientRecord.PreferredName)]
    public string? PreferredName { get; set; }

    /// <summary>
    /// Patient pronouns
    /// </summary>
    [AuditRedacted]
    [Column("pronouns")]
    [MaxLength(ColumnLengths.PatientRecord.Pronouns)]
    public string? Pronouns { get; set; }

    /// <summary>
    /// URL to patient avatar image
    /// </summary>
    [AuditRedacted]
    [Column("avatar_url")]
    [MaxLength(ColumnLengths.PatientRecord.AvatarUrl)]
    public string? AvatarUrl { get; set; }

    /// <summary>
    /// IANA timezone id (e.g. "Australia/Sydney"). Canonical source of patient timezone,
    /// replacing the deprecated per-profile <c>therapy_settings.timezone</c>. Drives
    /// wall-clock interpretation in alerts (time-of-day windows, DND, glucose-bucket
    /// schedule lookup) and analytics. Null until the patient sets it; readers must
    /// fall back gracefully.
    /// </summary>
    [Column("timezone")]
    [MaxLength(ColumnLengths.PatientRecord.Timezone)]
    public string? Timezone { get; set; }

    /// <summary>
    /// The owner answered the setup hub's insulin question with "none". Set only through the
    /// Devices setup item; any current insulin on record outweighs it.
    /// </summary>
    [AuditRedacted]
    [Column("takes_no_insulin")]
    public bool TakesNoInsulin { get; set; }

    /// <summary>
    /// Carbs absorbed per hour, in grams, for when the active therapy profile sets none; the
    /// profile's own rate wins. Kept out of the profile so a synced profile never carries it.
    /// </summary>
    [Column("carb_absorption_rate")]
    public int? CarbAbsorptionRate { get; set; }

    /// <summary>
    /// The <see cref="DiabetesPopulation"/> whose consensus targets the person's review is judged against;
    /// null is <see cref="TargetGroups.Default"/>. Chosen by the person, never inferred.
    /// </summary>
    [AuditRedacted]
    [Column("target_group")]
    public DiabetesPopulation? TargetGroup { get; set; }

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
