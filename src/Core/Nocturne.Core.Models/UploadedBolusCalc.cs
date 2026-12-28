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

    /// <summary>
    /// Serves the object the record holds, if any, in place of one another record gave the treatment. A record that holds
    /// one keeps what it was uploaded with, so an edit that takes it away is not given it back from the document it
    /// replaces (<see cref="UploadedRest.LostBy"/>).
    /// </summary>
    public static void Restore(Treatment treatment, IReadOnlyDictionary<string, object?>? record)
    {
        if (Of(record) is not { } held)
            return;

        treatment.BolusCalc = held;
        treatment.KeepsUploadedRest = true;
    }

    private static Dictionary<string, object>? Of(IReadOnlyDictionary<string, object?>? record) =>
        KeptField.Value(record, Field) switch
        {
            Dictionary<string, object> sent => sent,
            JsonElement { ValueKind: JsonValueKind.Object } stored => stored.Deserialize<Dictionary<string, object>>(),
            _ => null,
        };
}
