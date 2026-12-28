using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for continuous glucose monitor (CGM) readings
/// Maps to Nocturne.Core.Models.V4.SensorGlucose
/// </summary>
[Table(TableName)]
public class SensorGlucoseEntity : V4TimeSeriesEntityBase, ISyncDedupable, IDeviceAttributedEntity, IDuplicateFlagged, IWriteBackSent, IUpstreamFingerprinted, IMovedRow, IPersonEditedEntity, IPartlyMarkedEdits
{
    /// <summary>The table's name, as a <see cref="Nocturne.Core.Models.StoredTombstone"/> names it.</summary>
    public const string TableName = "sensor_glucose";

    /// <inheritdoc />
    [AuditIgnored]
    [ConcurrencyCheck]
    [Column("edited_fields")]
    public string[]? EditedFields { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("moved")]
    public bool Moved { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("upstream_fingerprint")]
    public string? UpstreamFingerprint { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("is_duplicate")]
    public bool IsDuplicate { get; set; }

    /// <summary>
    /// Whether another stream won this reading's bucket (<see cref="Core.Models.V4.CanonicalGlucoseStream"/>),
    /// so canonical reads leave it out. Meaningful on visible rows only (live, not a duplicate); written
    /// only by <see cref="Extensions.GlucoseStreamFlags"/>.
    /// </summary>
    [AuditIgnored]
    [Column("is_secondary_stream")]
    public bool IsSecondaryStream { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("written_live")]
    public bool WrittenLive { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("write_back_sent_fingerprint")]
    public string? WriteBackSentFingerprint { get; set; }

    /// <summary>
    /// FK to the patient's registered device record (resolved at ingest time)
    /// </summary>
    [Column("patient_device_id")]
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Stable per-source identifier for synchronization. Unlike <see cref="V4TimeSeriesEntityBase.LegacyId"/> (insert-only),
    /// a record matched by (DataSource, SyncIdentifier) is updated in place on re-import — required so
    /// timezone re-correction can move a reading's timestamp without duplicating it.
    /// </summary>
    [Column("sync_identifier")]
    [MaxLength(RecordColumnLengths.SyncIdentifier)]
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// Glucose value in mg/dL
    /// </summary>
    [Column("mgdl")]
    public double Mgdl { get; set; }

    /// <summary>
    /// CGM trend arrow direction (enum stored as string)
    /// </summary>
    [Column("direction")]
    [MaxLength(32)]
    public string? Direction { get; set; }

    /// <summary>
    /// Rate of glucose change in mg/dL per minute
    /// </summary>
    [Column("trend_rate")]
    public double? TrendRate { get; set; }

    /// <summary>
    /// Signal noise level (0-4)
    /// </summary>
    [Column("noise")]
    public int? Noise { get; set; }

    /// <summary>
    /// Raw filtered sensor value (scaled ADC)
    /// </summary>
    [Column("filtered")]
    public double? Filtered { get; set; }

    /// <summary>
    /// Raw unfiltered sensor value (scaled ADC)
    /// </summary>
    [Column("unfiltered")]
    public double? Unfiltered { get; set; }

    /// <summary>
    /// Glucose delta in mg/dL over the last 5 minutes
    /// </summary>
    [Column("delta")]
    public double? Delta { get; set; }

    /// <summary>
    /// Received signal strength the uploader reported for the reading
    /// </summary>
    [Column("rssi")]
    public int? Rssi { get; set; }

    /// <summary>
    /// The sensor's verdict on the reading (enum stored as string). Null when not reported.
    /// </summary>
    [Column("quality")]
    [MaxLength(16)]
    public string? Quality { get; set; }

    /// <summary>
    /// The vendor's raw state behind <see cref="Quality"/>. Null when not reported.
    /// </summary>
    [Column("sensor_status")]
    [MaxLength(ColumnLengths.SensorGlucose.SensorStatus)]
    [FitToColumn]
    public string? SensorStatus { get; set; }

    /// <summary>
    /// Which end of the sensor's range glucose was past (enum stored as string). Null when not reported.
    /// </summary>
    [Column("outside_sensor_range")]
    [MaxLength(16)]
    public string? OutsideSensorRange { get; set; }

    /// <summary>
    /// Whether this reading is smoothed or unsmoothed (enum stored as string). Null when unknown.
    /// </summary>
    [Column("glucose_processing")]
    [MaxLength(16)]
    public string? GlucoseProcessing { get; set; }

    /// <summary>
    /// Smoothed glucose value in mg/dL
    /// </summary>
    [Column("smoothed_mgdl")]
    public double? SmoothedMgdl { get; set; }

    /// <summary>
    /// Unsmoothed (raw) glucose value in mg/dL
    /// </summary>
    [Column("unsmoothed_mgdl")]
    public double? UnsmoothedMgdl { get; set; }
}
