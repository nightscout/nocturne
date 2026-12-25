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

    public static void Mark(SensorGlucose reading) =>
        reading.AdditionalProperties = KeptField.Add(reading.AdditionalProperties, Key, true);

    /// <summary>Carries the mark of <paramref name="stored"/> over to what an edit writes in its place.</summary>
    public static Dictionary<string, object?>? Kept(
        IReadOnlyDictionary<string, object?>? stored, Dictionary<string, object?>? written) =>
        KeptField.Bool(stored, Key) == true ? KeptField.Add(written, Key, true) : written;

    public static bool Is(SensorGlucose reading) => KeptField.Bool(reading.AdditionalProperties, Key) == true;
}
