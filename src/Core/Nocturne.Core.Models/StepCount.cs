using System.Text.Json.Serialization;
using Nocturne.Core.Models.Attributes;

namespace Nocturne.Core.Models;

/// <summary>
/// Step count (PebbleMovement) record, compatible with xDrip step count uploads.
/// Step count data is time-series movement data typically sourced from wearable devices via xDrip.
/// </summary>
/// <seealso cref="HeartRate"/>
/// <seealso cref="ProcessableDocumentBase"/>
public class StepCount : ProcessableDocumentBase
{
    /// <summary>
    /// MongoDB ObjectId
    /// </summary>
    [JsonPropertyName("_id")]
    public override string? Id { get; set; }

    /// <summary>
    /// ISO 8601 formatted creation timestamp
    /// </summary>
    [JsonPropertyName("created_at")]
    public override string? CreatedAt { get; set; }

    /// <summary>
    /// Timestamp in milliseconds since Unix epoch.
    /// Setting Mills converts the value to Timestamp internally (v1 compatibility).
    /// </summary>
    [JsonPropertyName("mills")]
    public override long Mills
    {
        get => Timestamp.ToMills();
        set => Timestamp = value.ToUtcDateTime();
    }

    /// <summary>
    /// Canonical timestamp as UTC DateTime (source of truth)
    /// </summary>
    [JsonPropertyName("timestamp")]
    public DateTime Timestamp { get; set; }

    /// <summary>
    /// UTC offset in minutes
    /// </summary>
    [JsonPropertyName("utcOffset")]
    public override int? UtcOffset { get; set; }

    /// <summary>
    /// Step count or movement metric value.
    /// May be an absolute total or a delta depending on <see cref="Source"/>.
    /// </summary>
    [JsonPropertyName("metric")]
    public int Metric { get; set; }

    /// <summary>
    /// An opaque device number on v4, stored as sent: a writer's value has no flag meaning here, so
    /// a value such as <c>585775070</c> is one device, not a set of bits. The bits mean something only
    /// on an xDrip <c>steps-total</c> upload, where <see cref="PossibleRunningTotalFlag"/> marks a
    /// running counter that step totals and chart bubbles leave out.
    /// </summary>
    [JsonPropertyName("source")]
    public int Source { get; set; }

    /// <summary>
    /// <see cref="Source"/> bit for a metric that may be a running counter reading rather than a
    /// count for its own interval, so adding it up would overcount. xDrip's <c>steps-total</c>
    /// uploads carry it. xDrip stores both kinds but uploads nothing that tells them apart.
    /// </summary>
    public const int PossibleRunningTotalFlag = 2;

    /// <summary>The <see cref="Type"/> of an xDrip step upload, and the prefix of its <see cref="SyncIdentifier"/>.</summary>
    public const string XDripStepsTotalType = "steps-total";

    /// <summary>
    /// Whether this is an xDrip <c>steps-total</c> record with <see cref="PossibleRunningTotalFlag"/> set, so step
    /// totals and chart bubbles must skip it. The sync key identifies a record stored before <see cref="Type"/> existed.
    /// </summary>
    public bool IsPossibleRunningTotal() =>
        (Source & PossibleRunningTotalFlag) != 0
        && (string.Equals(Type, XDripStepsTotalType, StringComparison.OrdinalIgnoreCase)
            || SyncIdentifier?.StartsWith(XDripStepsTotalType + ":", StringComparison.Ordinal) == true);

    /// <summary>
    /// The legacy <c>type</c> the record was uploaded with (xDrip sends <c>steps-total</c>), returned on
    /// the v1 activity read-back.
    /// </summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>
    /// Device identifier that recorded this reading
    /// </summary>
    [JsonPropertyName("device")]
    public string? Device { get; set; }

    [JsonPropertyName("enteredBy")]
    public string? EnteredBy { get; set; }

    /// <summary>
    /// Data source identifier indicating where this reading originated from
    /// </summary>
    [JsonPropertyName("data_source")]
    [NocturneOnly]
    public string? DataSource { get; set; }

    /// <summary>
    /// The source this record has on the Nocturne instance it was copied from, or null for a record that is no copy.
    /// Only the Nocturne Remote connector gives one.
    /// </summary>
    [JsonPropertyName("originSource")]
    [NocturneOnly]
    public string? OriginSource { get; set; }

    /// <summary>
    /// Stable per-source identifier for synchronization. When paired with <see cref="DataSource"/>,
    /// re-uploading the same measurement updates the existing record in place rather than duplicating it.
    /// </summary>
    [JsonPropertyName("syncIdentifier")]
    [NocturneOnly]
    public string? SyncIdentifier { get; set; }
}
