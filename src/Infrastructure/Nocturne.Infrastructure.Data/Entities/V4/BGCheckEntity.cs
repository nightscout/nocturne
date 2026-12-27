using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for blood glucose check records (finger stick or sensor check)
/// Maps to Nocturne.Core.Models.V4.BGCheck
/// </summary>
[Table("bg_checks")]
public class BGCheckEntity : V4TimeSeriesEntityBase, ISyncDedupable, IUpstreamFingerprinted, IDuplicateFlagged, IWriteBackSent, IPersonEditedEntity, IWireHashedKey
{
    /// <inheritdoc />
    [AuditIgnored]
    [Column("legacy_id_hash")]
    [MaxLength(MongoObjectId.Length)]
    public string? LegacyIdHash { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [ConcurrencyCheck]
    [Column("edited_fields")]
    public string[]? EditedFields { get; set; }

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
    /// Glucose value as entered by the user
    /// </summary>
    [Column("glucose")]
    public double Glucose { get; set; }

    /// <summary>
    /// Source type of the glucose reading (enum stored as string: Finger, Sensor)
    /// </summary>
    [Column("glucose_type")]
    [MaxLength(32)]
    [FitToColumn]
    public string? GlucoseType { get; set; }

    /// <summary>
    /// Unit of measurement for the glucose value (enum stored as string: MgDl, Mmol)
    /// </summary>
    [Column("units")]
    [MaxLength(32)]
    [FitToColumn]
    public string? Units { get; set; }

    /// <summary>
    /// Unique identifier for synchronization across platforms and devices.
    /// </summary>
    [Column("sync_identifier")]
    [MaxLength(RecordColumnLengths.SyncIdentifier)]
    public string? SyncIdentifier { get; set; }
}
