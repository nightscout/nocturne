namespace Nocturne.Core.Models;

/// <summary>
/// Carries the fields AAPS sends on an entry and reads back (<c>units</c>, <c>isReadOnly</c>, and the
/// <c>isCalibration</c> and <c>sensorMgdlAtPairing</c> of a calibration, without either of which an AAPS follower
/// drops it), and the <c>created_at</c> a v3 create stamps from <c>date</c>, into the V4 glucose record, so the
/// projected entry returns them as uploaded.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: Nightscout serves every field of an entry. The <c>isBackfill</c>, <c>receivedTime</c>,
/// <c>condition</c> and <c>isCalibration</c> of false that Loop sends are dropped: no client reads them, and they
/// would be stored with every reading.
/// </remarks>
public static class EntryUploadedFields
{
    public const string ClientId = "clientId";

    // The uploader's id is independent of the server's _id.
    public static string? ClientIdOf(Entry entry)
    {
        var id = KeptField.String(KeptField.Nullable(entry.AdditionalProperties), "id");
        return id is { Length: 36 } && Guid.TryParseExact(id, "D", out _) ? id : null;
    }

    private const string Units = "units";
    private const string CreatedAt = "created_at";
    private const string IsCalibration = "isCalibration";
    private const string SensorMgdlAtPairing = "sensorMgdlAtPairing";

    public static Dictionary<string, object?>? Keep(Entry entry)
    {
        var record = KeptField.Add(null, Units, entry.Units);
        record = KeptField.Add(record, ClientId, ClientIdOf(entry));
        record = KeptField.Add(record, UploadedAppFields.IsReadOnlyKey, entry.IsReadOnly);
        // Loop sends false with every sensor reading, where it says nothing.
        record = KeptField.Add(record, IsCalibration, entry.IsCalibration is true || string.Equals(entry.Type, "mbg", StringComparison.OrdinalIgnoreCase) ? entry.IsCalibration : null);
        record = KeptField.Add(record, SensorMgdlAtPairing, entry.SensorMgdlAtPairing);
        return KeptField.Add(record, CreatedAt, entry.CreatedAtIsStored ? entry.CreatedAt : null);
    }

    public static void Restore(Entry entry, IReadOnlyDictionary<string, object?>? record)
    {
        if (KeptField.String(record, ClientId) is { } clientId)
            (entry.AdditionalProperties ??= new())["id"] = clientId;
        entry.Units = KeptField.String(record, Units);
        entry.IsReadOnly = KeptField.Bool(record, UploadedAppFields.IsReadOnlyKey);
        entry.IsCalibration = KeptField.Bool(record, IsCalibration);
        entry.SensorMgdlAtPairing = KeptField.Double(record, SensorMgdlAtPairing);
        entry.CreatedAt = KeptField.String(record, CreatedAt);
        entry.CreatedAtIsStored = entry.CreatedAt is not null;
    }
}
