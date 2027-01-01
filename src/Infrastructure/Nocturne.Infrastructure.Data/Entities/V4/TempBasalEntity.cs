using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for temporary basal rate change records
/// Maps to Nocturne.Core.Models.V4.TempBasal
/// </summary>
[Table("temp_basals")]
public class TempBasalEntity : ITenantScoped, IAuditable, ISoftDeletable, IV4TimeSeriesEntity, ISyncDedupable, IDeviceLinkedEntity, IDeviceAttributedEntity, ISystemTimestamped, IUpstreamFingerprinted, IDuplicateFlagged, IWriteBackSent, IWriterStamped, IPersonEditedEntity, IPartlyMarkedEdits, IWireHashedKey
{
    /// <inheritdoc />
    [AuditIgnored]
    [ConcurrencyCheck]
    [Column("edited_fields")]
    public string[]? EditedFields { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("legacy_id_hash")]
    [MaxLength(MongoObjectId.Length)]
    public string? LegacyIdHash { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("is_duplicate")]
    public bool IsDuplicate { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("written_live")]
    public bool WrittenLive { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("write_back_sent_fingerprint")]
    public string? WriteBackSentFingerprint { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("upstream_fingerprint")]
    public string? UpstreamFingerprint { get; set; }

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
    /// Span start as UTC DateTime (timestamptz) — the instant the shared V4 repository base
    /// filters, orders and watermarks on, hence its <see cref="IObservationTimestamped"/> name.
    /// </summary>
    [Column("start_timestamp")]
    public DateTime Timestamp { get; set; }

    /// <summary>
    /// End timestamp as UTC DateTime (timestamptz, null if still active)
    /// </summary>
    [Column("end_timestamp")]
    public DateTime? EndTimestamp { get; set; }

    /// <summary>
    /// UTC offset in minutes
    /// </summary>
    [Column("utc_offset")]
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Device identifier that set this temp basal
    /// </summary>
    [Column("device")]
    [MaxLength(RecordColumnLengths.Provenance)]
    [FitToColumn]
    public string? Device { get; set; }

    /// <summary>
    /// Application that uploaded this record
    /// </summary>
    [Column("app")]
    [MaxLength(RecordColumnLengths.Provenance)]
    [FitToColumn]
    public string? App { get; set; }

    /// <summary>
    /// Origin data source identifier
    /// </summary>
    [Column("data_source")]
    [MaxLength(RecordColumnLengths.Provenance)]
    public string? DataSource { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("writer_grant_id")]
    public Guid? WriterGrantId { get; set; }

    /// <summary>
    /// Links records that were split from the same legacy Treatment
    /// </summary>
    [AuditIgnored]
    [Column("correlation_id")]
    public Guid? CorrelationId { get; set; }

    /// <summary>
    /// Original v1/v3 record ID for migration traceability
    /// </summary>
    [Column("legacy_id")]
    [MaxLength(RecordColumnLengths.LegacyId)]
    public string? LegacyId { get; set; }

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
    /// Temporary basal rate in units per hour; see <see cref="Core.Models.V4.TempBasal.Rate"/>.
    /// </summary>
    [Column("rate")]
    public double? Rate { get; set; }

    /// <summary>
    /// Scheduled basal rate that this temp basal overrides
    /// </summary>
    [Column("scheduled_rate")]
    public double? ScheduledRate { get; set; }

    /// <summary>
    /// Change from the scheduled rate in percent for a temp basal set relative to the schedule;
    /// null for an absolute temp. See <see cref="Core.Models.V4.TempBasal.Percent"/>.
    /// </summary>
    [Column("percent")]
    public double? Percent { get; set; }

    /// <summary>See <see cref="Core.Models.V4.TempBasal.ReportedPercent"/>.</summary>
    [Column("reported_percent")]
    public double? ReportedPercent { get; set; }

    /// <summary>See <see cref="Core.Models.V4.TempBasal.RateFromSchedule"/>.</summary>
    [Column("rate_from_schedule")]
    public bool RateFromSchedule { get; set; }

    /// <summary>See <see cref="Core.Models.V4.TempBasal.ExtendedBolusRate"/>.</summary>
    [Column("extended_bolus_rate")]
    public double? ExtendedBolusRate { get; set; }

    /// <summary>
    /// Origin of this temp basal (stored as the name of its enum value)
    /// </summary>
    [Column("origin")]
    [MaxLength(32)]
    public string Origin { get; set; } = null!;

    /// <summary>See <see cref="Core.Models.V4.TempBasal.OriginEvidence"/>, stored as its name.</summary>
    [Column("origin_evidence")]
    [MaxLength(16)]
    public string? OriginEvidence { get; set; }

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
    /// Stable per-source identifier for synchronization. Unlike <see cref="LegacyId"/> (insert-only),
    /// a record matched by (DataSource, SyncIdentifier) is updated in place on re-upload — required so
    /// uploader retries of the same pump event don't duplicate the span.
    /// </summary>
    [Column("sync_identifier")]
    [MaxLength(RecordColumnLengths.SyncIdentifier)]
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// Pump-specific record identifier for deduplication
    /// </summary>
    [Column("pump_record_id")]
    [MaxLength(RecordColumnLengths.PumpRecordId)]
    public string? PumpRecordId { get; set; }

    /// <summary>
    /// Foreign key to the ApsSnapshot table if this temp basal was enacted by an algorithm
    /// </summary>
    [Column("aps_snapshot_id")]
    public Guid? ApsSnapshotId { get; set; }

    /// <summary>
    /// Snapshot of insulin pharmacokinetic settings at the time this temp basal was set (JSONB).
    /// </summary>
    [Column("insulin_context", TypeName = "jsonb")]
    public string? InsulinContextJson { get; set; }

    /// <summary>
    /// Catch-all JSONB column for fields not mapped to dedicated columns
    /// </summary>
    [HoldsUploadedFields]
    [Column("additional_properties", TypeName = "jsonb")]
    public string? AdditionalPropertiesJson { get; set; }

    /// <summary>
    /// Soft-delete timestamp. When non-null the record is treated as deleted
    /// by the global query filter and is invisible above the repository layer.
    /// </summary>
    [AuditIgnored]
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}
