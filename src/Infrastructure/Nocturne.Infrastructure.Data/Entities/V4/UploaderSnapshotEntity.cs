using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for uploader/phone status snapshot records
/// Maps to Nocturne.Core.Models.V4.UploaderSnapshot
/// </summary>
[Table("uploader_snapshots")]
public class UploaderSnapshotEntity : V4TimeSeriesEntityBase, ISyncDedupable, IDeviceLinkedEntity, IWriteBackTracked, IUpstreamFingerprinted, IWriteBackSentId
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
    /// Uploader/phone name
    /// </summary>
    [Column("name")]
    [MaxLength(ColumnLengths.UploaderSnapshot.Name)]
    [FitToColumn]
    public string? Name { get; set; }

    /// <summary>
    /// Battery percentage (0-100)
    /// </summary>
    [Column("battery")]
    public int? Battery { get; set; }

    /// <summary>
    /// Battery voltage
    /// </summary>
    [Column("battery_voltage")]
    public double? BatteryVoltage { get; set; }

    /// <summary>
    /// Whether the device is currently charging
    /// </summary>
    [Column("is_charging")]
    public bool? IsCharging { get; set; }

    /// <summary>
    /// Device temperature
    /// </summary>
    [Column("temperature")]
    public double? Temperature { get; set; }

    /// <summary>
    /// Uploader type identifier
    /// </summary>
    [Column("type")]
    [MaxLength(ColumnLengths.UploaderSnapshot.Type)]
    [FitToColumn]
    public string? Type { get; set; }

    /// <summary>
    /// Whether the legacy status carried an <c>uploader</c> object.
    /// </summary>
    [Column("has_uploader_block")]
    public bool HasUploaderBlock { get; set; } = true;

    /// <summary>
    /// Foreign key to the Device table
    /// </summary>
    [Column("device_id")]
    public Guid? DeviceId { get; set; }
}
