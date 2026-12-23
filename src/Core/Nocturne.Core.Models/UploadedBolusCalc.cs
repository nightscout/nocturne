using System.Text.Json;

namespace Nocturne.Core.Models;

/// <summary>
/// Carries the <c>boluscalc</c> object a treatment was uploaded with onto one record it decomposes into, so the
/// treatment is served back with it as Nightscout stores it.
/// </summary>
public static class UploadedBolusCalc
{
    public const string Field = "boluscalc";

    public static Dictionary<string, object?>? AddTo(Dictionary<string, object?>? record, Treatment treatment) =>
        KeptField.Add(record, Field, treatment.BolusCalc);

    /// <summary>The uploaded object a record's additional properties hold, or null.</summary>
    public static Dictionary<string, object>? Of(IReadOnlyDictionary<string, object?>? record) =>
        KeptField.Value(record, Field) switch
        {
            Dictionary<string, object> sent => sent,
            JsonElement { ValueKind: JsonValueKind.Object } stored => stored.Deserialize<Dictionary<string, object>>(),
            _ => null,
        };
}
