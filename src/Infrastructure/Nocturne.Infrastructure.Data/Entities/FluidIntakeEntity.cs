using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>A drink a person logged (<see cref="Core.Models.FluidIntake"/>).</summary>
[Table("fluid_intakes")]
public class FluidIntakeEntity
    : ITenantScoped, ISoftDeletable, ISyncDedupable, ISystemTimestamped, IOriginalIdentified, IObservationTimestamped, IWriterStamped, IPersonEditedEntity
{
    /// <inheritdoc />
    [AuditIgnored]
    [ConcurrencyCheck]
    [Column("edited_fields")]
    public string[]? EditedFields { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>Row id, unique within its tenant: the primary key is <c>(TenantId, Id)</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>A MongoDB ObjectId the record was created with, kept as its route id.</summary>
    [Column("original_id")]
    [MaxLength(24)]
    public string? OriginalId { get; set; }

    /// <summary>When the drink was taken.</summary>
    [Column("timestamp")]
    public DateTime Timestamp { get; set; }

    /// <summary>The volume taken in, in millilitres.</summary>
    [Column("volume_ml")]
    public decimal VolumeMl { get; set; }

    [Column("device")]
    [MaxLength(RecordColumnLengths.HealthSampleLabel)]
    [FitToColumn]
    public string? Device { get; set; }

    [Column("entered_by")]
    [MaxLength(RecordColumnLengths.HealthSampleLabel)]
    [FitToColumn]
    public string? EnteredBy { get; set; }

    [Column("utc_offset")]
    public int? UtcOffset { get; set; }

    /// <summary>Origin data source identifier; first half of the sync-dedup key.</summary>
    [Column("data_source")]
    [MaxLength(RecordColumnLengths.Provenance)]
    public string? DataSource { get; set; }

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

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; } = DateTime.UtcNow;

    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Soft-delete timestamp. When non-null the record is hidden by the global query filter.</summary>
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}
