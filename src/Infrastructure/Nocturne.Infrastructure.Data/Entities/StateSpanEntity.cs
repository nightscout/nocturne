using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// PostgreSQL entity for StateSpan (pump modes, connectivity, overrides, profiles)
/// Maps to Nocturne.Core.Models.StateSpan
/// </summary>
[Table("state_spans")]
public class StateSpanEntity : ILegacyIdentified, IAuditable, IEntityTimestamped, ISystemTimestamped, IDuplicateFlagged, IWriterStamped, IWriteBackSent, IUpstreamFingerprinted, IWireHashedKey, IPersonEditedEntity, IPartlyMarkedEdits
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
    [Column("upstream_fingerprint")]
    public string? UpstreamFingerprint { get; set; }

    string? IUpstreamFingerprinted.UpstreamSource => Source;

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

    /// <summary>
    /// Identifier of the tenant this state span belongs to
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>Row id, unique within its tenant: the primary key is <c>(TenantId, Id)</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>
    /// State category (PumpMode, PumpConnectivity, Override, Profile)
    /// </summary>
    [Column("category")]
    [MaxLength(50)]
    [Required]
    public string Category { get; set; } = string.Empty;

    /// <summary>
    /// State within category (e.g., "Automatic", "Manual", "Connected")
    /// </summary>
    [Column("state")]
    [MaxLength(ColumnLengths.StateSpan.State)]
    [Required]
    public string State { get; set; } = string.Empty;

    /// <summary>
    /// When this state began as UTC DateTime (timestamptz)
    /// </summary>
    [Column("start_timestamp")]
    public DateTime StartTimestamp { get; set; }

    /// <summary>
    /// When this state ended as UTC DateTime (timestamptz, null = active)
    /// </summary>
    [Column("end_timestamp")]
    public DateTime? EndTimestamp { get; set; }

    /// <summary>
    /// Data source identifier (e.g., "glooko", "nightscout")
    /// </summary>
    [Column("source")]
    [MaxLength(ColumnLengths.StateSpan.Source)]
    public string? Source { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("writer_grant_id")]
    public Guid? WriterGrantId { get; set; }

    /// <summary>
    /// Category-specific metadata (stored as JSON)
    /// </summary>
    [HoldsUploadedFields]
    [Column("metadata", TypeName = "jsonb")]
    public string? MetadataJson { get; set; }

    /// <summary>
    /// Identifier from the source system, the re-import key. The domain model carries it as
    /// <c>StateSpan.OriginalId</c>.
    /// </summary>
    [Column("original_id")]
    [MaxLength(ColumnLengths.StateSpan.LegacyId)]
    public string? LegacyId { get; set; }

    /// <summary>
    /// ID of the span that superseded this one (self-referencing FK)
    /// </summary>
    [Column("superseded_by_id")]
    public Guid? SupersededById { get; set; }

    /// <summary>
    /// Whether the 24 hour history clamp shows the span only because a history-limited writer moved or removed the
    /// span that had ended it before the window, or opened it from a record the clamp hides
    /// (<see cref="Extensions.WithheldSpanSources"/>).
    /// </summary>
    [AuditIgnored]
    [Column("reopened_into_window")]
    public bool ReopenedIntoWindow { get; set; }

    /// <summary>
    /// Soft-delete timestamp. When non-null the record is treated as deleted
    /// by the global query filter and is invisible above the repository layer.
    /// </summary>
    [AuditIgnored]
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }

    /// <summary>
    /// System tracking: when record was created
    /// </summary>
    [AuditIgnored]
    [Column("created_at")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// System tracking: when record was last updated
    /// </summary>
    [AuditIgnored]
    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <inheritdoc />
    [AuditIgnored]
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; } = DateTime.UtcNow;

    /// <inheritdoc />
    /// <remarks>
    /// The v3 history cursor. <see cref="UpdatedAt"/> is the edit time a person sees and stays put when a
    /// duplicate group's served copy changes.
    /// </remarks>
    [AuditIgnored]
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; } = DateTime.UtcNow;
}
