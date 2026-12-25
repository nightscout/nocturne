using System.Text.Json.Serialization;
using NJsonSchema.Annotations;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Device event record (site change, sensor start, pump battery change, etc.).
/// </summary>
/// <remarks>
/// This is the V4 equivalent of legacy <see cref="Treatment"/> records whose event type
/// represents a device lifecycle action (e.g., "Site Change", "Sensor Start", "Pump Battery Change").
/// The <see cref="EventType"/> is a strongly-typed <see cref="DeviceEventType"/> enum rather than
/// a freeform string.
/// </remarks>
/// <seealso cref="Treatment"/>
/// <seealso cref="IV4Record"/>
/// <seealso cref="DeviceEventType"/>
/// <seealso cref="Device"/>
/// <seealso cref="Note"/>
[JsonSchemaFlatten]
public class DeviceEvent : V4RecordBase, IDeviceAttributed, ISyncIdentified, IPersonEditable, ISiteSource
{
    /// <inheritdoc />
    [JsonIgnore]
    public InlineSite? InlineSite { get; set; }

    /// <inheritdoc />
    [JsonIgnore]
    public string[]? EditedFields { get; set; }

    /// <summary>
    /// Foreign key to the <see cref="Device"/> table.
    /// </summary>
    public Guid? DeviceId { get; set; }

    /// <summary>
    /// Foreign key to the <see cref="PatientDevice"/> table.
    /// </summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Type of device event (e.g. <see cref="DeviceEventType.SiteChange"/>,
    /// <see cref="DeviceEventType.SensorStart"/>).
    /// </summary>
    public DeviceEventType EventType { get; set; }

    /// <summary>
    /// The kind a stored row holds when <see cref="EventType"/> reads it as <see cref="DeviceEventType.Unknown"/>,
    /// as stored; null for every other event. Never on the wire.
    /// </summary>
    [JsonIgnore]
    public string? StoredEventType { get; set; }

    /// <summary>
    /// Free-text notes about the device event
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>
    /// APS system sync/deduplication identifier (used by Loop and AAPS)
    /// </summary>
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// Whether Nocturne or a connector inferred this event from readings, the warm-up gap in a CGM's
    /// readings or a rise in a pump's reservoir or battery level, rather than an uploader or the user
    /// recording it. Set by the writer that inferred it and never changed afterwards.
    /// </summary>
    /// <remarks>
    /// Omitted when false: the generated Java SDK rejects fields it does not know, so a client built
    /// before this field existed would fail to parse the response to every event it uploads.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsInferred { get; set; }

    /// <summary>
    /// For a change inferred from a rise in a level, the time in Unix milliseconds of the reading that
    /// showed the rise: the change happened between <see cref="V4RecordBase.Mills"/>, the last reading
    /// of the old level, and this. Null for every other event.
    /// </summary>
    /// <remarks>Omitted when null, for the reason <see cref="IsInferred"/> gives.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LatestPossibleMills { get; set; }
}
