using System.Text.Json;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Widget;

namespace Nocturne.Widget.Contracts;

/// <summary>
/// What a DataHub glucose event means to a client. <c>dataUpdate</c> carries entries bare; a storage
/// <c>create</c> carries the <c>{ colName, doc, beyondClockSkew }</c> envelope the server builds as
/// <c>StorageDocumentEvent</c>.
/// </summary>
public static class GlucoseHubEvents
{
    /// <summary>The collection whose storage events hold glucose readings.</summary>
    public const string EntriesCollection = "entries";

    /// <summary>
    /// The reading in a storage <c>create</c> envelope, or null when the event is for another collection,
    /// is flagged as dated past the server's clock-skew bound, or holds no glucose value.
    /// </summary>
    public static V4GlucoseReading? ReadingFromCreate(JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object)
            return null;

        if (!envelope.TryGetProperty("colName", out var colName)
            || colName.ValueKind != JsonValueKind.String
            || colName.GetString() != EntriesCollection)
            return null;

        if (envelope.TryGetProperty("beyondClockSkew", out var beyond) && beyond.ValueKind == JsonValueKind.True)
            return null;

        return envelope.TryGetProperty("doc", out var doc) ? ReadingFromEntry(doc) : null;
    }

    /// <summary>
    /// The readings in a <c>dataUpdate</c> payload: the entries of its <c>sgvs</c> array, then those of
    /// the payload itself when it is an array.
    /// </summary>
    public static IReadOnlyList<V4GlucoseReading> ReadingsFromDataUpdate(JsonElement data)
    {
        var readings = new List<V4GlucoseReading>();

        if (data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("sgvs", out var sgvs)
            && sgvs.ValueKind == JsonValueKind.Array)
            AddReadings(readings, sgvs);

        if (data.ValueKind == JsonValueKind.Array)
            AddReadings(readings, data);

        return readings;
    }

    private static void AddReadings(List<V4GlucoseReading> readings, JsonElement entries)
    {
        foreach (var entry in entries.EnumerateArray())
        {
            var reading = ReadingFromEntry(entry);
            if (reading is not null)
                readings.Add(reading);
        }
    }

    private static V4GlucoseReading? ReadingFromEntry(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object || Number(entry, "sgv") is not { } sgv)
            return null;

        var direction = Direction.NONE;
        if (entry.TryGetProperty("direction", out var dirProp)
            && dirProp.ValueKind == JsonValueKind.String
            && DirectionExtensions.TryParse(dirProp.GetString(), out var parsed))
            direction = parsed;

        return new V4GlucoseReading
        {
            Sgv = sgv.GetDouble(),
            Direction = direction,
            TrendRate = Number(entry, "trendRate")?.GetDouble(),
            Delta = Number(entry, "delta")?.GetDouble(),
            Mills = (Number(entry, "mills") ?? Number(entry, "date"))?.GetInt64() ?? 0,
        };
    }

    private static JsonElement? Number(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value : null;
}
