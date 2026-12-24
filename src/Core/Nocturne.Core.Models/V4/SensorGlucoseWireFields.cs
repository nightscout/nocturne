using Nocturne.Core.Constants;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// The v1/v3 form of <see cref="SensorGlucose.Direction"/>, <see cref="SensorGlucose.Quality"/>, <see cref="SensorGlucose.SensorStatus"/> and
/// <see cref="SensorGlucose.OutsideSensorRange"/>: how an <c>sgv</c> entry's <c>direction</c>, <c>quality</c>,
/// <c>sensorStatus</c> and <c>outsideSensorRange</c> keys become the typed columns, and how they are served back.
/// </summary>
/// <remarks>
/// Nightscout serves an entry's keys back as they were uploaded. The typed columns hold only a
/// <see cref="GlucoseDirection"/>, a known quality, a known side and the first <see cref="ColumnLengths.SensorGlucose.SensorStatus"/> characters of the
/// status, so an uploaded value they cannot hold as sent is kept beside the record and served in
/// their place, for as long as it still reads as what the columns hold. A later v4 write that changes
/// a column therefore wins over the kept text.
/// </remarks>
public static class SensorGlucoseWireFields
{
    private const string DirectionKey = "direction";
    private const string QualityKey = "quality";
    private const string SensorStatusKey = "sensorStatus";
    private const string OutsideSensorRangeKey = "outsideSensorRange";

    /// <summary>The <see cref="GlucoseDirection"/> <paramref name="text"/> names, or null, as for a triple arrow or <c>CGM ERROR</c>.</summary>
    public static GlucoseDirection? ParseDirection(string? text) =>
        DirectionExtensions.TryParse(text, out var direction) ? direction.ToGlucoseDirection() : null;

    /// <summary>The <see cref="SensorGlucoseQuality"/> <paramref name="text"/> names, as <see cref="EnumNames.TryParseDefined{TEnum}"/> reads it, or null.</summary>
    public static SensorGlucoseQuality? ParseQuality(string? text) =>
        EnumNames.TryParseDefined<SensorGlucoseQuality>(text, out var quality) ? quality : null;

    /// <summary>The <see cref="SensorRangeSide"/> <paramref name="text"/> names, read as <see cref="ParseQuality"/> reads a quality, or null.</summary>
    public static SensorRangeSide? ParseRangeSide(string? text) =>
        EnumNames.TryParseDefined<SensorRangeSide>(text, out var side) ? side : null;

    /// <summary><paramref name="text"/> as the <see cref="SensorGlucose.SensorStatus"/> column holds it.</summary>
    public static string? FitSensorStatus(string? text) =>
        text is null ? null : ColumnText.Fit(text, ColumnLengths.SensorGlucose.SensorStatus);

    /// <summary><paramref name="record"/> with the uploaded text of each key the columns cannot hold as sent.</summary>
    public static Dictionary<string, object?>? Keep(Entry entry, Dictionary<string, object?>? record)
    {
        record = KeptField.Add(record, DirectionKey,
            entry.Direction is { } direction && ParseDirection(direction)?.ToWireString() != direction ? direction : null);
        record = KeptField.Add(record, QualityKey,
            entry.Quality is { } quality && ParseQuality(quality)?.ToString() != quality ? quality : null);
        record = KeptField.Add(record, OutsideSensorRangeKey,
            entry.OutsideSensorRange is { } side && ParseRangeSide(side)?.ToString() != side ? side : null);
        return KeptField.Add(record, SensorStatusKey,
            entry.SensorStatus is { } status && FitSensorStatus(status) != status ? status : null);
    }

    /// <summary>
    /// <paramref name="record"/> less each kept upload that no longer reads as the columns a write sets
    /// (<paramref name="direction"/>, <paramref name="quality"/>, <paramref name="status"/>, <paramref name="outside"/>), so a value a later write replaced never
    /// comes back after another.
    /// </summary>
    public static Dictionary<string, object?>? Settled(
        Dictionary<string, object?>? record, GlucoseDirection? direction, SensorGlucoseQuality? quality, string? status,
        SensorRangeSide? outside)
    {
        var staleDirection = KeptField.String(record, DirectionKey) is { } keptDirection && ParseDirection(keptDirection) != direction;
        var staleQuality = KeptField.String(record, QualityKey) is { } keptQuality && ParseQuality(keptQuality) != quality;
        var staleStatus = KeptField.String(record, SensorStatusKey) is { } keptStatus && FitSensorStatus(keptStatus) != status;
        var staleSide = KeptField.String(record, OutsideSensorRangeKey) is { } keptSide && ParseRangeSide(keptSide) != outside;
        if (!staleDirection && !staleQuality && !staleStatus && !staleSide)
            return record;

        var settled = new Dictionary<string, object?>(record!);
        if (staleDirection)
            settled.Remove(DirectionKey);
        if (staleQuality)
            settled.Remove(QualityKey);
        if (staleStatus)
            settled.Remove(SensorStatusKey);
        if (staleSide)
            settled.Remove(OutsideSensorRangeKey);
        return settled.Count > 0 ? settled : null;
    }

    /// <summary>Sets the four keys on <paramref name="entry"/> from <paramref name="reading"/>'s columns, or the kept text that still reads as them.</summary>
    public static void Restore(Entry entry, SensorGlucose reading)
    {
        var keptDirection = KeptField.String(reading.AdditionalProperties, DirectionKey);
        entry.Direction = keptDirection is not null && ParseDirection(keptDirection) == reading.Direction
            ? keptDirection
            : reading.Direction?.ToWireString();

        var keptQuality = KeptField.String(reading.AdditionalProperties, QualityKey);
        entry.Quality = keptQuality is not null && ParseQuality(keptQuality) == reading.Quality
            ? keptQuality
            : reading.Quality?.ToString();

        var keptStatus = KeptField.String(reading.AdditionalProperties, SensorStatusKey);
        entry.SensorStatus = keptStatus is not null && FitSensorStatus(keptStatus) == reading.SensorStatus
            ? keptStatus
            : reading.SensorStatus;

        var keptSide = KeptField.String(reading.AdditionalProperties, OutsideSensorRangeKey);
        entry.OutsideSensorRange = keptSide is not null && ParseRangeSide(keptSide) == reading.OutsideSensorRange
            ? keptSide
            : reading.OutsideSensorRange?.ToString();
    }
}
