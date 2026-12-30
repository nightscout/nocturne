using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Widget;

/// <summary>
/// Widget-friendly summary response providing essential diabetes management data.
/// Designed for compact consumption by mobile widgets, watch faces, and other constrained displays.
/// </summary>
public class V4SummaryResponse
{
    /// <summary>
    /// Current glucose reading: the newest one, however old it is, or the primary CGM's while
    /// <see cref="CurrentHoldsUntilMills"/> is set. Null when there is none, and when the newest one has no value.
    /// </summary>
    [JsonPropertyName("current")]
    public V4GlucoseReading? Current { get; set; }

    /// <summary>
    /// Set while a CGM is named the primary and sends: <see cref="Current"/> is that CGM's reading, and stays the current
    /// one until it sends another or until this time, although another CGM may have a newer reading. In milliseconds
    /// since Unix epoch.
    /// </summary>
    [JsonPropertyName("currentHoldsUntilMills")]
    public long? CurrentHoldsUntilMills { get; set; }

    /// <summary>
    /// What needs a person's eye about the primary CGM: it sends no usable readings, or it ended and another CGM is in
    /// use. Null otherwise, when the read failed, on a public share, and when the caller may not read glucose.
    /// </summary>
    [JsonPropertyName("primaryCgm")]
    public V4PrimaryCgmNotice? PrimaryCgm { get; set; }

    /// <summary>
    /// Historical glucose readings for trend display.
    /// Ordered from oldest to newest, without readings that have no value.
    /// </summary>
    [JsonPropertyName("history")]
    public List<V4GlucoseReading> History { get; set; } = [];

    /// <summary>
    /// Current insulin on board in units. 0 when <see cref="IobKnown"/> is false.
    /// </summary>
    [JsonPropertyName("iob")]
    public double Iob { get; set; }

    /// <summary>
    /// Whether <see cref="Iob"/> is a calculated value. False when no insulin stood in the window,
    /// the calculation failed, or the caller may not read treatments, so a 0 there is not a real zero. On a
    /// public share only a value a device reported is known.
    /// </summary>
    [JsonPropertyName("iobKnown")]
    public bool IobKnown { get; set; }

    /// <summary>
    /// When <see cref="IobKnown"/> is false because the calculation lacked settings, every one it
    /// lacked; null when IOB is known, no insulin stood in the window, the calculation failed, or older insulin
    /// that the reader may not see could still act.
    /// </summary>
    [JsonPropertyName("iobMissingSettings")]
    public IReadOnlyList<MissingTherapySetting>? IobMissingSettings { get; set; }

    /// <summary>
    /// Current carbs on board in grams. 0 when <see cref="CobKnown"/> is false.
    /// </summary>
    [JsonPropertyName("cob")]
    public double Cob { get; set; }

    /// <summary>
    /// Whether <see cref="Cob"/> is a calculated value. False when no carbs stood in the window and no
    /// device reported a total, the calculation failed, or the caller may not read treatments, so a 0
    /// there is not a real zero. On a public share only a value a device reported is known.
    /// </summary>
    [JsonPropertyName("cobKnown")]
    public bool CobKnown { get; set; }

    /// <summary>
    /// When <see cref="CobKnown"/> is false because the calculation lacked settings, every one it
    /// lacked; null when COB is known, no carbs stood in the window, the calculation failed, or older insulin
    /// or carbs that the reader may not see could still act.
    /// </summary>
    [JsonPropertyName("cobMissingSettings")]
    public IReadOnlyList<MissingTherapySetting>? CobMissingSettings { get; set; }

    /// <summary>
    /// Where <see cref="Iob"/> came from and how long it holds. Null when <see cref="IobKnown"/> is false.
    /// </summary>
    [JsonPropertyName("iobDetail")]
    public V4OnBoardDetail? IobDetail { get; set; }

    /// <summary>
    /// Where <see cref="Cob"/> came from and how long it holds. Null when <see cref="CobKnown"/> is false.
    /// </summary>
    [JsonPropertyName("cobDetail")]
    public V4OnBoardDetail? CobDetail { get; set; }

    /// <summary>
    /// The basal rate now, from the pump's records or the schedule. Null when neither gives one, the
    /// read failed, or the caller may not read treatments: that is unknown, not zero. On a public share it is a
    /// pump's temp basal record that covers now, else null.
    /// </summary>
    [JsonPropertyName("basal")]
    public V4BasalStatus? Basal { get; set; }

    /// <summary>
    /// The newest cycle of the automated insulin delivery system. Null when there was none in the last
    /// 6 hours, the read failed, or the caller may not read devices.
    /// </summary>
    [JsonPropertyName("loop")]
    public V4LoopStatus? Loop { get; set; }

    /// <summary>
    /// The last long-acting dose, present when the tenant records basal injections and no temp
    /// basals in the last 24 hours. Null otherwise.
    /// </summary>
    [JsonPropertyName("basalInjection")]
    public V4BasalInjectionStatus? BasalInjection { get; set; }

    /// <summary>
    /// Current status of active trackers.
    /// Includes device ages, consumable status, and scheduled events.
    /// </summary>
    [JsonPropertyName("trackers")]
    public List<V4TrackerStatus> Trackers { get; set; } = [];

    /// <summary>
    /// The open alert of a warning or critical rule to show: one that sounds now before one that is
    /// silenced, then the most severe, then the newest. Null when there is none, and when
    /// <see cref="AlarmKnown"/> is false.
    /// </summary>
    [JsonPropertyName("alarm")]
    public V4AlarmState? Alarm { get; set; }

    /// <summary>
    /// Whether the alerts were read. False when the read failed or the caller may not read alerts, so a
    /// null <see cref="Alarm"/> then does not mean that no alarm is active. True when the field is
    /// absent: a server that does not send it is taken at its word.
    /// </summary>
    [JsonPropertyName("alarmKnown")]
    public bool AlarmKnown { get; set; } = true;

    /// <summary>
    /// Predicted glucose values.
    /// Null if predictions are not available.
    /// </summary>
    [JsonPropertyName("predictions")]
    public V4Predictions? Predictions { get; set; }

    /// <summary>
    /// The bounds <see cref="Current"/>'s <see cref="V4GlucoseReading.Status"/> was classified
    /// against: the tenant's enabled threshold alert rules over the configured defaults, or the
    /// defaults alone on a public share. A rule whose limit is the profile's target takes part only for a
    /// caller who may read the therapy profile. Null when there is no current reading, the thresholds
    /// could not be read, or the caller may not read glucose.
    /// </summary>
    [JsonPropertyName("thresholds")]
    public V4GlucoseThresholds? Thresholds { get; set; }

    /// <summary>
    /// How old the newest reading may be, in milliseconds, before the server classifies it as
    /// <see cref="V4.GlucoseStatus.Stale"/>. A display that keeps a reading on screen between
    /// polls, or after it loses its connection, ages the reading against this.
    /// </summary>
    [JsonPropertyName("staleAfterMills")]
    public long StaleAfterMills { get; set; }

    /// <summary>
    /// Server timestamp when this response was generated in milliseconds since Unix epoch.
    /// Useful for calculating data freshness on the client.
    /// </summary>
    [JsonPropertyName("serverMills")]
    public long ServerMills { get; set; }
}
