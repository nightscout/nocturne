using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// PostgreSQL entity for StepCount records
/// Maps to Nocturne.Core.Models.StepCount
/// </summary>
[Table("step_counts")]
public class StepCountEntity
    : ITenantScoped, ISoftDeletable, ISyncDedupable, ISystemTimestamped, IOriginalIdentified, IObservationTimestamped, IWriterStamped,
        IOriginSourced,
        IUpstreamFingerprinted, IWriteBackFingerprinted, IPersonEditedEntity
{
    /// <inheritdoc />
    [AuditIgnored]
    [ConcurrencyCheck]
    [Column("edited_fields")]
    public string[]? EditedFields { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("upstream_fingerprint")]
    public string? UpstreamFingerprint { get; set; }

    string? IUpstreamFingerprinted.UpstreamKey => OriginalId;

    /// <summary>
    /// Identifier of the tenant this step count record belongs to
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>Row id, unique within its tenant: the primary key is <c>(TenantId, Id)</c>.</summary>
    public Guid Id { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("write_back_sent_fingerprint")]
    public string? WriteBackSentFingerprint { get; set; }

    /// <summary>
    /// Original MongoDB ObjectId as string for reference/migration tracking
    /// </summary>
    [Column("original_id")]
    [MaxLength(24)]
    public string? OriginalId { get; set; }

    /// <summary>
    /// Canonical timestamp as UTC DateTime (timestamptz)
    /// </summary>
    [Column("timestamp")]
    public DateTime Timestamp { get; set; }

    /// <summary>
    /// Step count or movement metric value (absolute total or delta, depending on source bitmask)
    /// </summary>
    [Column("metric")]
    public int Metric { get; set; }

    /// <summary>
    /// Source bitmask. Bit 0 set indicates an absolute step count total; otherwise a delta.
    /// Bit 1 set marks a metric that may be a running counter reading, which totals skip.
    /// </summary>
    [Column("source")]
    public int Source { get; set; }

    /// <summary>
    /// Legacy activity <c>type</c> as uploaded
    /// </summary>
    [Column("type")]
    public string? Type { get; set; }

    /// <summary>
    /// Device identifier that recorded this reading
    /// </summary>
    [Column("device")]
    [MaxLength(RecordColumnLengths.HealthSampleLabel)]
    [FitToColumn]
    public string? Device { get; set; }

    /// <summary>
    /// Who entered this record
    /// </summary>
    [Column("entered_by")]
    [MaxLength(RecordColumnLengths.HealthSampleLabel)]
    [FitToColumn]
    public string? EnteredBy { get; set; }

    /// <summary>
    /// UTC offset in minutes
    /// </summary>
    [Column("utc_offset")]
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Origin data source identifier; first half of the sync-dedup key.
    /// </summary>
    [Column("data_source")]
    [MaxLength(RecordColumnLengths.Provenance)]
    public string? DataSource { get; set; }

    /// <inheritdoc />
    [Column("origin_source")]
    [MaxLength(RecordColumnLengths.Provenance)]
    [FitToColumn]
    public string? OriginSource { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("writer_grant_id")]
    public Guid? WriterGrantId { get; set; }

    /// <summary>
    /// Stable per-source identifier; second half of the sync-dedup key. A create
    /// matching an existing (DataSource, SyncIdentifier) row updates it in place.
    /// </summary>
    [Column("sync_identifier")]
    [MaxLength(RecordColumnLengths.SyncIdentifier)]
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// System tracking: when record was inserted
    /// </summary>
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// System tracking: when record was last updated
    /// </summary>
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Soft-delete timestamp. When non-null the record is hidden by the global query filter.
    /// </summary>
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}
