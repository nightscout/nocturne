namespace Nocturne.Core.Models.V4;

/// <summary>
/// Marks a reading that a connector stored from a device already silent for a while: it tells what
/// happened, not what the glucose is. An alert rule ages such a reading from its own time, and every other
/// one from when it was stored.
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

    public static bool Is(SensorGlucose reading) => KeptField.Bool(reading.AdditionalProperties, Key) == true;
}
