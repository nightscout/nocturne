namespace Nocturne.Core.Models;

/// <summary>
/// Carries the <c>syncIdentifier</c> Loop and Trio name a record by into the additional properties of a
/// V4 record whose sync identifier column the decomposer does not fill (a temp basal, a bolus calculation),
/// so the projected treatment returns it and an edit write-back sends keeps it.
/// </summary>
/// <remarks>
/// A bolus calculation has no such column. A temp basal has one (<see cref="V4.TempBasal.SyncIdentifier"/>),
/// but records are matched on it with their data source, so filling it from an upload through the
/// Nightscout API would start matching those temp basals on it. A temp basal a V4 client wrote with the
/// column and no kept id serves the column.
/// </remarks>
public static class UploadedSyncIdentifier
{
    public const string Key = "syncIdentifier";

    public static Dictionary<string, object?>? Keep(Dictionary<string, object?>? record, Treatment treatment) =>
        KeptField.Add(record, Key, treatment.SyncIdentifier);

    /// <summary>Serves the id the record kept, else <paramref name="column"/>, the record's own sync identifier column.</summary>
    public static void Restore(Treatment treatment, IReadOnlyDictionary<string, object?>? record, string? column = null) =>
        treatment.SyncIdentifier = KeptField.String(record, Key) ?? column;
}
