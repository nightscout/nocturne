namespace Nocturne.Core.Models;

/// <summary>
/// Carries the <c>syncIdentifier</c> Loop and Trio name a record by into the additional properties of a
/// V4 record the decomposer gives no sync identifier column (a temp basal, a bolus calculation), so the
/// projected treatment returns it and an edit write-back sends keeps it.
/// </summary>
public static class UploadedSyncIdentifier
{
    public const string Key = "syncIdentifier";

    public static Dictionary<string, object?>? Keep(Dictionary<string, object?>? record, Treatment treatment) =>
        KeptField.Add(record, Key, treatment.SyncIdentifier);

    public static void Restore(Treatment treatment, IReadOnlyDictionary<string, object?>? record) =>
        treatment.SyncIdentifier = KeptField.String(record, Key);
}
