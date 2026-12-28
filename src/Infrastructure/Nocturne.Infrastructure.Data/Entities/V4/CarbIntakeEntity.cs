using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for carbohydrate intake records
/// Maps to Nocturne.Core.Models.V4.CarbIntake
/// </summary>
[Table("carb_intakes")]
public class CarbIntakeEntity : V4TimeSeriesEntityBase, ISyncDedupable, IUpstreamFingerprinted, IDuplicateFlagged, IKeepsStayedCopies, IPersonEditedEntity, IWireHashedKey
{
    /// <inheritdoc />
    [AuditIgnored]
    [Column("legacy_id_hash")]
    [MaxLength(MongoObjectId.Length)]
    public string? LegacyIdHash { get; set; }

    /// <summary>
    /// The hash the carbs write-back splits off this meal go upstream under (<see cref="PreBolusSplit.WriteBackCarbsHash"/>),
    /// kept as <see cref="IWireHashedKey.LegacyIdHash"/> is.
    /// </summary>
    [AuditIgnored]
    [Column("split_carbs_hash")]
    [MaxLength(MongoObjectId.Length)]
    public string? SplitCarbsHash { get; set; }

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
    [Column("stayed_copy_ids")]
    public Guid[]? StayedCopyIds { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("upstream_fingerprint")]
    public string? UpstreamFingerprint { get; set; }

    /// <summary>
    /// Carbohydrates in grams
    /// </summary>
    [Column("carbs")]
    public double Carbs { get; set; }

    /// <summary>
    /// Unique identifier for synchronization across platforms and devices.
    /// </summary>
    [Column("sync_identifier")]
    [MaxLength(RecordColumnLengths.SyncIdentifier)]
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// The time at which the carbohydrates were consumed according to the device record.
    /// </summary>
    [Column("carb_time")]
    public double? CarbTime { get; set; }

    /// <summary>
    /// Expected duration for carbohydrate absorption in minutes.
    /// </summary>
    [Column("absorption_time")]
    public int? AbsorptionTime { get; set; }

    /// <summary>
    /// Fat consumed in grams, when the source reports macros
    /// </summary>
    [Column("fat_grams")]
    public double? FatGrams { get; set; }

    /// <summary>
    /// Protein consumed in grams, when the source reports macros
    /// </summary>
    [Column("protein_grams")]
    public double? ProteinGrams { get; set; }
}
