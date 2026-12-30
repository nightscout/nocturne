using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Core.Models.V4;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for device event records (site change, sensor start, etc.)
/// Maps to Nocturne.Core.Models.V4.DeviceEvent
/// </summary>
[Table("device_events")]
public class DeviceEventEntity : V4TimeSeriesEntityBase, ISyncDedupable, IDeviceLinkedEntity, IDeviceAttributedEntity, IUpstreamFingerprinted, IDuplicateFlagged, IWriteBackSent, IPersonEditedEntity, IWireHashedKey, ISiteSource
{
    /// <inheritdoc />
    [NotMapped]
    public InlineSite? InlineSite { get; set; }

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
    /// Type of device event stored as string (e.g. "SiteChange", "SensorStart")
    /// </summary>
    [Column("event_type")]
    [MaxLength(64)]
    public string EventType { get; set; } = string.Empty;

    /// <summary>
    /// Free-text notes about the device event
    /// </summary>
    [Column("notes")]
    public string? Notes { get; set; }

    /// <inheritdoc cref="Nocturne.Core.Models.V4.DeviceEvent.IsInferred"/>
    [Column("is_inferred")]
    public bool IsInferred { get; set; }

    /// <summary>
    /// Whether the tenant's sensor change detection is off and this row is one of its inferences:
    /// <see cref="Nocturne.Infrastructure.Data.NocturneDbContext.InferredSensorSessionFilterKey"/> hides it
    /// from every read. Written only by <see cref="Nocturne.Infrastructure.Data.Extensions.InferredSensorSessionVisibility"/>,
    /// so a reader that cannot see the setting, a public share, sees the mark.
    /// </summary>
    [AuditIgnored]
    [Column("inference_hidden")]
    public bool InferenceHidden { get; set; }

    /// <inheritdoc cref="Nocturne.Core.Models.V4.DeviceEvent.LatestPossibleMills"/>
    [Column("latest_possible_mills")]
    public long? LatestPossibleMills { get; set; }

    /// <summary>
    /// Unique identifier for synchronization across platforms and devices.
    /// </summary>
    [Column("sync_identifier")]
    [MaxLength(RecordColumnLengths.SyncIdentifier)]
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// Foreign key to the Device table.
    /// </summary>
    [Column("device_id")]
    public Guid? DeviceId { get; set; }

    /// <summary>
    /// Foreign key to the PatientDevice table.
    /// </summary>
    [Column("patient_device_id")]
    public Guid? PatientDeviceId { get; set; }
}
