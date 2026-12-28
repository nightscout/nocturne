using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for pump status snapshot records
/// Maps to Nocturne.Core.Models.V4.PumpSnapshot
/// </summary>
[Table("pump_snapshots")]
public class PumpSnapshotEntity : V4TimeSeriesEntityBase, ISyncDedupable, IDeviceLinkedEntity, IPatientDeviceLinkedEntity, IWriteBackTracked, IUpstreamFingerprinted, IWriteBackSentId
{
    /// <inheritdoc />
    [AuditIgnored]
    [Column("write_back_sent_id")]
    public string? WriteBackSentId { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("upstream_fingerprint")]
    public string? UpstreamFingerprint { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("written_live")]
    public bool WrittenLive { get; set; }

    /// <summary>
    /// Stable per-source identifier for synchronization. Unlike <see cref="V4TimeSeriesEntityBase.LegacyId"/> (insert-only),
    /// a record matched by (DataSource, SyncIdentifier) is updated in place on re-upload — required so
    /// uploader retries of the same loop cycle don't duplicate the snapshot.
    /// </summary>
    [Column("sync_identifier")]
    [MaxLength(RecordColumnLengths.SyncIdentifier)]
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// Pump manufacturer name
    /// </summary>
    [Column("manufacturer")]
    [MaxLength(ColumnLengths.PumpSnapshot.Manufacturer)]
    [FitToColumn]
    public string? Manufacturer { get; set; }

    /// <summary>
    /// Pump model name
    /// </summary>
    [Column("model")]
    [MaxLength(ColumnLengths.PumpSnapshot.Model)]
    [FitToColumn]
    public string? Model { get; set; }

    /// <summary>
    /// Reservoir level in units
    /// </summary>
    [Column("reservoir")]
    public double? Reservoir { get; set; }

    /// <summary>
    /// Human-readable reservoir display string
    /// </summary>
    [Column("reservoir_display")]
    [MaxLength(ColumnLengths.PumpSnapshot.ReservoirDisplay)]
    [FitToColumn]
    public string? ReservoirDisplay { get; set; }

    /// <summary>
    /// Battery percentage (0-100)
    /// </summary>
    [Column("battery_percent")]
    public int? BatteryPercent { get; set; }

    /// <summary>
    /// Battery voltage
    /// </summary>
    [Column("battery_voltage")]
    public double? BatteryVoltage { get; set; }

    /// <summary>
    /// Whether the pump is currently delivering a bolus
    /// </summary>
    [Column("bolusing")]
    public bool? Bolusing { get; set; }

    /// <summary>
    /// Whether the pump is suspended
    /// </summary>
    [Column("suspended")]
    public bool? Suspended { get; set; }

    /// <summary>
    /// Pump status string
    /// </summary>
    [Column("pump_status")]
    [MaxLength(ColumnLengths.PumpSnapshot.PumpStatus)]
    [FitToColumn]
    public string? PumpStatus { get; set; }

    /// <summary>
    /// Canonical closed-loop operating mode (a PumpModeState name, e.g. "Automatic"/"Manual")
    /// </summary>
    [Column("pump_mode")]
    [MaxLength(ColumnLengths.PumpSnapshot.PumpMode)]
    [FitToColumn]
    public string? PumpMode { get; set; }

    /// <summary>
    /// Pump clock time
    /// </summary>
    [Column("clock")]
    [MaxLength(ColumnLengths.PumpSnapshot.Clock)]
    [FitToColumn]
    public string? Clock { get; set; }

    /// <summary>
    /// Foreign key to the Device table
    /// </summary>
    [Column("device_id")]
    public Guid? DeviceId { get; set; }

    /// <summary>
    /// Foreign key to the PatientDevice table.
    /// </summary>
    [Column("patient_device_id")]
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Pump-reported total IOB (when no APS algorithm is running)
    /// </summary>
    [Column("iob")]
    public double? Iob { get; set; }

    /// <summary>
    /// Pump-reported bolus IOB
    /// </summary>
    [Column("bolus_iob")]
    public double? BolusIob { get; set; }

    /// <summary>
    /// <see cref="Core.Models.AapsPumpReport.ScheduledBasalRate"/>. This and the two columns after it are derived from
    /// <c>additional_properties</c>, which holds them as sent, and no API serves them.
    /// </summary>
    [AuditIgnored]
    [Column("scheduled_basal_rate")]
    public double? ScheduledBasalRate { get; set; }

    /// <summary><see cref="Core.Models.AapsPumpReport.ActiveProfileName"/>.</summary>
    [AuditIgnored]
    [Column("active_profile_name")]
    [MaxLength(ColumnLengths.PumpSnapshot.ActiveProfileName)]
    [FitToColumn]
    public string? ActiveProfileName { get; set; }

    /// <summary><see cref="Core.Models.AapsPumpReport.LastContactAt"/>.</summary>
    [AuditIgnored]
    [Column("last_pump_contact_at")]
    public DateTime? LastPumpContactAt { get; set; }
}
