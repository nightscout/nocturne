namespace Nocturne.Core.Models;

/// <summary>
/// Carries the fields AAPS sends on a pump treatment (<c>type</c>, <c>isValid</c>, <c>pumpType</c>,
/// <c>pumpSerial</c>, and the <c>endId</c> of the pump event that ended it) into a V4 record, or into
/// the metadata of a span (<see cref="KeepInMetadata"/>), so the projected treatment returns them as uploaded.
/// </summary>
/// <remarks>
/// Only <c>isValid: true</c> is kept: a treatment uploaded with <c>isValid: false</c> is stored
/// deleted. On a record, <c>pumpId</c> lives in the pump record id, which a connector also sets, so it is
/// served only for a record whose uploader described its pump.
/// </remarks>
public static class UploadedPumpFields
{
    private const string Type = "type";
    private const string IsValid = "isValid";
    private const string PumpType = "pumpType";
    private const string PumpSerial = "pumpSerial";

    private const string PumpId = "pumpId";
    private const string EndId = "endId";

    public static Dictionary<string, object?>? Keep(Dictionary<string, object?>? record, Treatment treatment) =>
        KeepIdentity(KeptField.Add(record, Type, treatment.BolusType), treatment);

    public static void Restore(Treatment treatment, IReadOnlyDictionary<string, object?>? record, string? pumpRecordId)
    {
        treatment.BolusType = KeptField.String(record, Type);
        RestoreIdentity(treatment, record);
        treatment.PumpId = ServedPumpId(record, pumpRecordId);
    }

    /// <summary>
    /// The pump record id of a record after <paramref name="edit"/>. An edit without a <c>pumpId</c> takes the id away
    /// only when the record was served with one. A connector's record is not, and the connector tells the pump events
    /// it holds by that id.
    /// </summary>
    public static string? RecordIdAfterEdit(
        Treatment edit, IReadOnlyDictionary<string, object?>? storedRecord, string? storedPumpRecordId) =>
        edit.PumpId?.ToString()
        ?? (ServedPumpId(storedRecord, storedPumpRecordId) is null ? storedPumpRecordId : null);

    private static long? ServedPumpId(IReadOnlyDictionary<string, object?>? record, string? pumpRecordId) =>
        (KeptField.String(record, PumpType) is not null || KeptField.String(record, PumpSerial) is not null)
        && long.TryParse(pumpRecordId, out var pumpId)
            ? pumpId
            : null;

    /// <summary>
    /// Keeps <c>isValid</c>, <c>pumpType</c>, <c>pumpSerial</c>, <c>endId</c> and the <c>pumpId</c>, with no
    /// <c>type</c>, in the additional properties of a record that has no pump record id of its own. AAPS
    /// finds its records by them.
    /// </summary>
    public static Dictionary<string, object?>? KeepWithPumpId(Dictionary<string, object?>? record, Treatment treatment) =>
        KeptField.Add(KeepIdentity(record, treatment), PumpId, treatment.PumpId);

    /// <summary>Serves what <see cref="KeepWithPumpId"/> kept.</summary>
    public static void RestoreWithPumpId(Treatment treatment, IReadOnlyDictionary<string, object?>? record)
    {
        RestoreIdentity(treatment, record);
        treatment.PumpId = KeptField.Long(record, PumpId);
    }

    /// <summary>
    /// <see cref="KeepWithPumpId"/> into the metadata of the state span or profile activation the treatment is
    /// stored as. An empty <c>pumpType</c> or <c>pumpSerial</c> is kept as <c>""</c>, as a record keeps it.
    /// </summary>
    public static void KeepInMetadata(IDictionary<string, object> metadata, Treatment treatment) =>
        KeptField.CopyInto(metadata, KeepWithPumpId(null, treatment));

    /// <summary>Serves what <see cref="KeepInMetadata"/> kept; the <c>pumpId</c> is served whatever else was kept.</summary>
    public static void RestoreFromMetadata(Treatment treatment, IDictionary<string, object>? metadata)
    {
        RestoreIdentity(treatment, KeptField.OfMetadata(metadata));
        treatment.PumpId = (long?)metadata.TryReadDecimal(PumpId);
        treatment.EndId = (long?)metadata.TryReadDecimal(EndId);
    }

    private static Dictionary<string, object?>? KeepIdentity(Dictionary<string, object?>? record, Treatment treatment)
    {
        record = KeptField.Add(record, IsValid, treatment.IsValid is true ? true : null);
        record = KeptField.Add(record, PumpType, treatment.PumpType);
        record = KeptField.Add(record, EndId, treatment.EndId);
        return KeptField.Add(record, PumpSerial, treatment.PumpSerial);
    }

    private static void RestoreIdentity(Treatment treatment, IReadOnlyDictionary<string, object?>? record)
    {
        treatment.IsValid = KeptField.Bool(record, IsValid) is true ? true : null;
        treatment.PumpType = KeptField.String(record, PumpType);
        treatment.PumpSerial = KeptField.String(record, PumpSerial);
        treatment.EndId = KeptField.Long(record, EndId);
    }
}
