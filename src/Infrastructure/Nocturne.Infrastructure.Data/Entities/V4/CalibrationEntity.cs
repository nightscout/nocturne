using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for CGM sensor calibration records
/// Maps to Nocturne.Core.Models.V4.Calibration
/// </summary>
[Table(TableName)]
public class CalibrationEntity : V4TimeSeriesEntityBase, IWriteBackSent, IUpstreamFingerprinted, IMovedRow, IPersonEditedEntity, IPartlyMarkedEdits
{
    /// <summary>The table's name, as a <see cref="Nocturne.Core.Models.StoredTombstone"/> names it.</summary>
    public const string TableName = "calibrations";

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
    [Column("written_live")]
    public bool WrittenLive { get; set; }

    /// <inheritdoc />
    [AuditIgnored]
    [Column("write_back_sent_fingerprint")]
    public string? WriteBackSentFingerprint { get; set; }

    /// <summary>
    /// Calibration slope value
    /// </summary>
    [Column("slope")]
    public double? Slope { get; set; }

    /// <summary>
    /// Calibration intercept value
    /// </summary>
    [Column("intercept")]
    public double? Intercept { get; set; }

    /// <summary>
    /// Calibration scale value
    /// </summary>
    [Column("scale")]
    public double? Scale { get; set; }
}
