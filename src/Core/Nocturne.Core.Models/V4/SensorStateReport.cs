using NJsonSchema.Annotations;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// What a device status reported about its CGM sensor: the state, mapped to <see cref="SensorState"/>
/// when the status was decomposed, which alert rules read (docs/alerts/engine-semantics.md §4, sensor
/// state), the life the sensor has left and its transmitter's battery.
/// </summary>
/// <remarks>
/// A status writes one whenever it states any of the three. A state its source's allowlist does not map
/// writes one with no <see cref="State"/> (why is on the API's <c>ReportedSensorStates</c>), and a status
/// that states no state at all writes one with no <see cref="ReportedField"/>, which says nothing of the
/// state and never replaces an older one.
/// It shares the status's <see cref="IV4Record.CorrelationId"/> with the
/// status's other snapshots and its <see cref="DeviceStatusExtras"/>, which still hold the section the
/// value came from. Neither source says when the state began, so there is no start.
/// </remarks>
/// <seealso cref="PumpSnapshot"/>
/// <seealso cref="UploaderSnapshot"/>
[JsonSchemaFlatten]
public class SensorStateReport : V4RecordBase
{
    /// <summary>
    /// The mapped state, or null for a value outside the allowlist or a stored state this build cannot
    /// read, which reads as no state, never as ok.
    /// </summary>
    public SensorState? State { get; set; }

    /// <summary>
    /// The field the source stated the state in: <see cref="CareLinkField"/> or <see cref="XDripJsField"/>.
    /// Empty when it stated none.
    /// </summary>
    public string ReportedField { get; set; } = string.Empty;

    /// <summary>The value as the source sent it: a CareLink name, or an xdrip-js session code in decimal.</summary>
    public string ReportedValue { get; set; } = string.Empty;

    /// <summary>The transmitter's battery in percent, 0 to 100; null when the status states none that can be true.</summary>
    public int? TransmitterBatteryPercent { get; set; }

    /// <summary>
    /// The minutes the sensor says it has left; null when the status states none that can be true. It is
    /// the sensor's own count, and not the age Nocturne follows from sensor starts.
    /// </summary>
    public int? SensorLifeLeftMinutes { get; set; }

    /// <summary>CareLink's <c>cgm.sensorState</c>, for Medtronic Guardian sensors.</summary>
    public const string CareLinkField = "cgm.sensorState";

    /// <summary>The <c>xdripjs.state</c> session code Lookout, Logger and xdrip-js send for Dexcom G5 and G6.</summary>
    public const string XDripJsField = "xdripjs.state";
}
