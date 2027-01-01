namespace Nocturne.Core.Models.V4;

/// <summary>
/// The mark of a person's answer on a sensitivity or target range schedule: they corrected its values, or said that they
/// are right. It holds for those values: a write of others drops it, and a write of the same keeps it.
/// </summary>
public static class CheckedTherapyValues
{
    /// <summary>The <c>additional_properties</c> key, named for the correction it first stood for alone.</summary>
    public const string Key = "correctedHere";

    public static bool Holds(V4RecordBase? schedule) => schedule?.AdditionalProperties?.ContainsKey(Key) == true;

    public static void Mark(V4RecordBase schedule) => (schedule.AdditionalProperties ??= [])[Key] = true;
}
