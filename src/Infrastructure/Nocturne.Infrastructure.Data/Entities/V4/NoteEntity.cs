using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for user note or annotation records
/// Maps to Nocturne.Core.Models.V4.Note
/// </summary>
[Table("notes")]
public class NoteEntity : V4TimeSeriesEntityBase, ISyncDedupable, IUpstreamFingerprinted, IDuplicateFlagged, IWriteBackSent, IPersonEditedEntity, IPartlyMarkedEdits, IWireHashedKey, IMemberStamped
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

    /// <inheritdoc />
    [AuditIgnored]
    [Column("created_by_subject_id")]
    public Guid? CreatedBySubjectId { get; set; }

    /// <summary>
    /// Note text content
    /// </summary>
    [Column("text")]
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Original event type (user-specified freeform)
    /// </summary>
    [Column("event_type")]
    [MaxLength(ColumnLengths.Note.EventType)]
    [FitToColumn]
    public string? EventType { get; set; }

    /// <summary>
    /// Whether this note is an announcement
    /// </summary>
    [Column("is_announcement")]
    public bool IsAnnouncement { get; set; }

    /// <summary>
    /// Unique identifier for synchronization across platforms and devices.
    /// </summary>
    [Column("sync_identifier")]
    [MaxLength(RecordColumnLengths.SyncIdentifier)]
    public string? SyncIdentifier { get; set; }
}
