using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for CGM sensor calibration records
/// Maps to Nocturne.Core.Models.V4.Calibration
/// </summary>
[Table("calibrations")]
public class CalibrationEntity : V4TimeSeriesEntityBase, IWriteBackSent, IUpstreamFingerprinted
{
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
