using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for blood glucose meter readings
/// Maps to Nocturne.Core.Models.V4.MeterGlucose
/// </summary>
[Table(TableName)]
public class MeterGlucoseEntity : V4TimeSeriesEntityBase, IDeviceAttributedEntity, IWriteBackSent, IUpstreamFingerprinted, IMovedRow, IPersonEditedEntity, IPartlyMarkedEdits
{
    /// <summary>The table's name, as a <see cref="Nocturne.Core.Models.StoredTombstone"/> names it.</summary>
    public const string TableName = "meter_glucose";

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
    /// FK to the PatientDevice (meter) this reading is attributed to
    /// </summary>
    [Column("patient_device_id")]
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Glucose value in mg/dL
    /// </summary>
    [Column("mgdl")]
    public double Mgdl { get; set; }
}
