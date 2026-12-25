namespace Nocturne.Core.Models.V4;

/// <summary>
/// Marks a reading that a connector stored from a device already silent for a while: it tells what
/// happened, not what the glucose is, so no alert rule reads its value as the current one.
/// </summary>
/// <remarks>
/// The reading's age alone cannot say this: a device whose clock is slow, or a long sync interval, dates a
/// current reading as far back.
/// </remarks>
public static class StoredAfterSilence
{
    private const string Key = "storedAfterSilence";

    public static void Mark(SensorGlucose reading) => reading.AdditionalProperties = AddTo(reading.AdditionalProperties);

    /// <summary>A copy of <paramref name="record"/> with the mark.</summary>
    public static Dictionary<string, object?> AddTo(IReadOnlyDictionary<string, object?>? record) =>
        new(record ?? new Dictionary<string, object?>()) { [Key] = true };

    public static bool Is(SensorGlucose reading) => IsIn(reading.AdditionalProperties);

    public static bool IsIn(IReadOnlyDictionary<string, object?>? record) => KeptField.Bool(record, Key) == true;
}
