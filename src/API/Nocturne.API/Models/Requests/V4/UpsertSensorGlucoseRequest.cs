using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// Request body for upserting a CGM sensor glucose reading via the V4 API.
/// </summary>
/// <seealso cref="Validators.V4.UpsertSensorGlucoseRequestValidator"/>
/// <seealso cref="Nocturne.API.Controllers.V4.Glucose.SensorGlucoseController"/>
public class UpsertSensorGlucoseRequest : IBulkUpsertRequest
{
    /// <summary>
    /// When the sensor reading was taken.
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>
    /// UTC offset in minutes at the time of the event, for local-time display.
    /// </summary>
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Identifier of the CGM transmitter or receiver.
    /// </summary>
    public string? Device { get; set; }

    /// <summary>
    /// Optional reference to the registered <see cref="PatientDevice"/> that produced the reading.
    /// Must resolve to one of the caller's registered devices. When omitted on create, the server
    /// attempts attribution from <see cref="Device"/> and <see cref="DataSource"/>; when omitted on
    /// update, the existing link is preserved. A create that updates a stored reading keeps its link when
    /// the server finds no single device. Send the empty GUID
    /// (<c>00000000-0000-0000-0000-000000000000</c>) to state that the reading came from no registered
    /// device: the link is cleared and server-side attribution is skipped for this request.
    /// </summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Name of the application that submitted this record.
    /// </summary>
    public string? App { get; set; }

    /// <summary>
    /// Upstream data source identifier.
    /// </summary>
    public string? DataSource { get; set; }

    /// <summary>
    /// Glucose reading in mg/dL (validated 0-10,000). Required unless <see cref="SmoothedMgdl"/> or
    /// <see cref="UnsmoothedMgdl"/> is sent, which then gives the reading.
    /// </summary>
    public double? Mgdl { get; set; }

    /// <summary>
    /// Glucose trend direction (rising, falling, stable, etc.).
    /// </summary>
    public GlucoseDirection? Direction { get; set; }

    /// <summary>
    /// Rate of glucose change in mg/dL per minute.
    /// </summary>
    public double? TrendRate { get; set; }

    /// <summary>
    /// Sensor noise level indicator (device-specific scale).
    /// </summary>
    public int? Noise { get; set; }

    /// <summary>
    /// Raw filtered sensor value (scaled ADC)
    /// </summary>
    public double? Filtered { get; set; }

    /// <summary>
    /// Raw unfiltered sensor value (scaled ADC)
    /// </summary>
    public double? Unfiltered { get; set; }

    /// <summary>
    /// Glucose delta in mg/dL over the last 5 minutes
    /// </summary>
    public double? Delta { get; set; }

    /// <summary>
    /// Received signal strength the uploader reported for the reading
    /// </summary>
    public int? Rssi { get; set; }

    /// <summary>
    /// Whether the sensor trusted the value. Null when the uploader doesn't know.
    /// </summary>
    public SensorGlucoseQuality? Quality { get; set; }

    /// <summary>
    /// The vendor's raw state behind <see cref="Quality"/>, e.g. <c>G7:Errors/info2</c>.
    /// </summary>
    public string? SensorStatus { get; set; }

    /// <summary>
    /// Set when the CGM showed LOW (<c>Below</c>) or HIGH (<c>Above</c>), because glucose was past what it
    /// can measure. Still send a number in <see cref="Mgdl"/>, at the edge of the range or just past it: alerts
    /// use it. Null when the sensor did not say. Do not work it out from the number.
    /// </summary>
    public SensorRangeSide? OutsideSensorRange { get; set; }

    /// <summary>
    /// Whether this glucose value is smoothed or unsmoothed.
    /// Accepted values: "Smoothed", "Unsmoothed". Case-insensitive. Null for unknown.
    /// </summary>
    public string? GlucoseProcessing { get; set; }

    /// <summary>
    /// Smoothed glucose value in mg/dL, when known.
    /// </summary>
    public double? SmoothedMgdl { get; set; }

    /// <summary>
    /// Unsmoothed (raw) glucose value in mg/dL, when known.
    /// </summary>
    public double? UnsmoothedMgdl { get; set; }

    /// <summary>
    /// Upstream record identifier within <see cref="DataSource"/>. A create whose pair matches a
    /// stored reading updates it in place, so a re-upload does not duplicate it. Ignored on update:
    /// the stored value is kept.
    /// </summary>
    public string? SyncIdentifier { get; set; }
}
