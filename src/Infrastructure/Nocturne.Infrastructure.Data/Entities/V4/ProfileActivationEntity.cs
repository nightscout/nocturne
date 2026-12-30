using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for <see cref="Core.Models.V4.ProfileActivation"/>. The inherited
/// <see cref="V4TimeSeriesEntityBase.Timestamp"/> is the start, mapped to <c>start_timestamp</c>.
/// </summary>
[Table("profile_activations")]
public class ProfileActivationEntity
    : V4TimeSeriesEntityBase, ISyncDedupable, IDeviceLinkedEntity, IDeviceAttributedEntity, IUpstreamFingerprinted, IWriteBackSent, IWireHashedKey
{
    /// <inheritdoc />
    [AuditIgnored]
    [Column("legacy_id_hash")]
    [MaxLength(MongoObjectId.Length)]
    public string? LegacyIdHash { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("written_live")]
    public bool WrittenLive { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("write_back_sent_fingerprint")]
    public string? WriteBackSentFingerprint { get; set; }

    [Column("end_timestamp")]
    public DateTime? EndTimestamp { get; set; }

    /// <summary>
    /// Whether the 24 hour history clamp shows the activation only because a history-limited writer moved or removed the
    /// one that had ended it before the window (<see cref="Extensions.WithheldSpanSources"/>).
    /// </summary>
    [AuditIgnored]
    [Column("reopened_into_window")]
    public bool ReopenedIntoWindow { get; set; }

    [Column("phase")]
    [MaxLength(16)]
    public string Phase { get; set; } = null!;

    [Column("origin")]
    [MaxLength(16)]
    public string Origin { get; set; } = null!;

    [Column("base_profile_name")]
    [MaxLength(RecordColumnLengths.ProfileName)]
    public string BaseProfileName { get; set; } = null!;

    [Column("percentage")]
    public int Percentage { get; set; } = 100;

    [Column("timeshift_ms")]
    public long TimeshiftMs { get; set; }

    [Column("requested_duration_ms")]
    public long? RequestedDurationMs { get; set; }

    [Column("requested_activation_id")]
    public Guid? RequestedActivationId { get; set; }

    [Column("snapshot", TypeName = "jsonb")]
    public string? SnapshotJson { get; set; }

    [Column("snapshot_is_customized")]
    public bool SnapshotIsCustomized { get; set; }

    [Column("entered_by")]
    [MaxLength(ColumnLengths.ProfileActivation.EnteredBy)]
    [FitToColumn]
    public string? EnteredBy { get; set; }

    [Column("ended_at")]
    public DateTime? EndedAt { get; set; }

    [Column("ended_by")]
    [MaxLength(256)]
    public string? EndedBy { get; set; }

    [Column("sync_identifier")]
    [MaxLength(RecordColumnLengths.SyncIdentifier)]
    public string? SyncIdentifier { get; set; }

    [Column("device_id")]
    public Guid? DeviceId { get; set; }

    [Column("patient_device_id")]
    public Guid? PatientDeviceId { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("upstream_fingerprint")]
    public string? UpstreamFingerprint { get; set; }
}
