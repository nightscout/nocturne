using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for patient device records (pumps, CGMs, pens, etc.)
/// Maps to Nocturne.Core.Models.V4.PatientDevice
/// </summary>
[Table("patient_devices")]
public class PatientDeviceEntity : ITenantScoped, IAuditable, ISoftDeletable, ISystemTimestamped, IIdentified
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
    /// Category of device stored as string (e.g. "InsulinPump", "CGM")
    /// </summary>
    [Column("device_category")]
    [MaxLength(32)]
    public string DeviceCategory { get; set; } = string.Empty;

    /// <summary>
    /// Device manufacturer name
    /// </summary>
    [Column("manufacturer")]
    [MaxLength(ColumnLengths.PatientDevice.Manufacturer)]
    [FitToColumn]
    public string Manufacturer { get; set; } = string.Empty;

    /// <summary>
    /// Device model name
    /// </summary>
    [Column("model")]
    [MaxLength(ColumnLengths.PatientDevice.Model)]
    [FitToColumn]
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Reference to the device catalog entry (e.g. "dexcom-g7")
    /// </summary>
    [Column("catalog_id")]
    [MaxLength(ColumnLengths.PatientDevice.CatalogId)]
    public string? CatalogId { get; set; }

    /// <summary>
    /// AID algorithm stored as string (e.g. "OpenAps", "Loop", "ControlIQ")
    /// </summary>
    [Column("aid_algorithm")]
    [MaxLength(32)]
    public string? AidAlgorithm { get; set; }

    /// <summary>
    /// Device serial number
    /// </summary>
    [Column("serial_number")]
    [MaxLength(ColumnLengths.PatientDevice.SerialNumber)]
    public string? SerialNumber { get; set; }

    /// <summary>
    /// FK to canonical Device record (resolved via serial number)
    /// </summary>
    [Column("device_id")]
    public Guid? DeviceId { get; set; }

    /// <summary>
    /// Date the device was started/activated
    /// </summary>
    [Column("start_date")]
    public DateOnly? StartDate { get; set; }

    /// <summary>
    /// Date the device was deactivated/replaced
    /// </summary>
    [Column("end_date")]
    public DateOnly? EndDate { get; set; }

    /// <summary>
    /// Whether this device is currently in use
    /// </summary>
    [Column("is_current")]
    public bool IsCurrent { get; set; }

    /// <summary>
    /// Explicit priority among overlapping devices of the same category (lower = higher priority, null = unranked)
    /// </summary>
    [Column("rank")]
    public int? Rank { get; set; }

    /// <summary>
    /// Whether a person named this CGM the primary: at most one device of a tenant, deleted ones included. The flag
    /// stays when the device ends or is deleted, and counts only while the device is in use
    /// (<see cref="Core.Contracts.V4.Repositories.IPatientDeviceRepository.GetNamedPrimaryAsync"/>).
    /// </summary>
    [Column("is_primary")]
    public bool IsPrimary { get; set; }

    /// <summary>
    /// When a write last changed which records the device explains, until its history has been gone through for that
    /// write (<see cref="Core.Contracts.V4.Repositories.IPatientDeviceRepository.GetUnexplainedAsync"/>). A later write
    /// takes the place of an earlier one, so finishing the earlier one leaves the later one to do.
    /// </summary>
    [AuditIgnored]
    [Column("unexplained_since")]
    public DateTime? UnexplainedSince { get; set; }

    /// <summary>
    /// Free-text notes about the device
    /// </summary>
    [Column("notes")]
    [MaxLength(ColumnLengths.PatientDevice.Notes)]
    [FitToColumn]
    public string? Notes { get; set; }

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
